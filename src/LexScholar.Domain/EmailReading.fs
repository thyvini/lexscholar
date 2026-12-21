/// Pure domain types and rules for self-contained email readings (F009):
/// validated recipient/time/timezone values, the closed send-outcome
/// classifier, stored schedule/delivery shapes, the pure MIME builder, and
/// the PT-BR reading prompt. No I/O; expected failures are `Result` values.
namespace LexScholar.Domain

open System
open System.Net
open System.Text

/// The one and only Gmail scope F009 requests or accepts: send-only.
module GmailSendScope =
    [<Literal>]
    let value = "https://www.googleapis.com/auth/gmail.send"

    /// True only when the exact `gmail.send` token appears in a scope string.
    let hasSendScope (scope: string) : bool =
        if String.IsNullOrWhiteSpace scope then false
        else
            scope.Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.exists (fun token -> String.Equals(token, value, StringComparison.Ordinal))

/// Why a recipient address was rejected locally.
[<RequireQualifiedAccess>]
type RecipientValidationError =
    | BlankRecipient
    | RecipientTooLong
    | InvalidRecipient

/// A validated recipient address: trimmed, `1..254` chars, exactly one `@`,
/// no whitespace/control characters, and a dotted domain with non-empty labels.
type RecipientEmail = { Value: string }

module RecipientEmail =
    [<Literal>]
    let maximumLength = 254

    let create (raw: string) : Result<RecipientEmail, RecipientValidationError> =
        if isNull raw then Error RecipientValidationError.BlankRecipient
        else
            let trimmed = raw.Trim()
            if trimmed.Length = 0 then Error RecipientValidationError.BlankRecipient
            elif trimmed.Length > maximumLength then Error RecipientValidationError.RecipientTooLong
            elif trimmed |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c) then
                Error RecipientValidationError.InvalidRecipient
            else
                let atPositions =
                    trimmed
                    |> Seq.indexed
                    |> Seq.filter (fun (_, c) -> c = '@')
                    |> Seq.map fst
                    |> Seq.toList
                match atPositions with
                | [ at ] ->
                    let local = trimmed.Substring(0, at)
                    let domain = trimmed.Substring(at + 1)
                    if String.IsNullOrEmpty local || String.IsNullOrEmpty domain then
                        Error RecipientValidationError.InvalidRecipient
                    elif not (domain.Contains('.')) then
                        Error RecipientValidationError.InvalidRecipient
                    elif domain.Split('.') |> Array.exists String.IsNullOrEmpty then
                        Error RecipientValidationError.InvalidRecipient
                    else
                        Ok { Value = trimmed }
                | _ -> Error RecipientValidationError.InvalidRecipient

    /// `first-char-of-local + "***@" + domain` (a one-character local part
    /// reveals nothing: `"***@domain"`). Never contains the full local part;
    /// input without exactly one non-empty local/domain pair masks to `"***"`.
    let maskRecipient (value: string) : string =
        if isNull value then "***"
        else
            let trimmed = value.Trim()
            match trimmed.Split('@') with
            | [| local; domain |] when not (String.IsNullOrEmpty local) && not (String.IsNullOrEmpty domain) ->
                if local.Length = 1 then $"***@{domain}"
                else $"{local[0]}***@{domain}"
            | _ -> "***"

    /// Masked form of a validated recipient — the only form ever displayed.
    let mask (email: RecipientEmail) : string =
        if isNull (box email) then "***" else maskRecipient email.Value

/// Why a daily-schedule time of day was rejected locally.
[<RequireQualifiedAccess>]
type ReadingTimeOfDayError =
    | InvalidTimeOfDay

/// A strict `HH:MM` time of day (two digits each, `00..23`:`00..59`).
type ReadingTimeOfDay = { Value: string }

module ReadingTimeOfDay =
    let private isDigit (c: char) = c >= '0' && c <= '9'

    let create (raw: string) : Result<ReadingTimeOfDay, ReadingTimeOfDayError> =
        if isNull raw || raw.Length <> 5 || raw[2] <> ':' then
            Error ReadingTimeOfDayError.InvalidTimeOfDay
        elif
            not (isDigit raw[0] && isDigit raw[1] && isDigit raw[3] && isDigit raw[4])
        then
            Error ReadingTimeOfDayError.InvalidTimeOfDay
        else
            let hour = Int32.Parse(raw.Substring(0, 2))
            let minute = Int32.Parse(raw.Substring(3, 2))
            if hour > 23 || minute > 59 then Error ReadingTimeOfDayError.InvalidTimeOfDay
            else Ok { Value = raw }

/// Why a schedule timezone id was rejected locally.
[<RequireQualifiedAccess>]
type ReadingTimeZoneError =
    | BlankTimeZoneId
    | TimeZoneIdTooLong
    | InvalidTimeZoneId

/// A trimmed timezone id string (`1..100`, no control characters). Resolution
/// against OS zones happens in Application/Infrastructure, never in Domain.
type ReadingTimeZoneId = { Value: string }

module ReadingTimeZoneId =
    [<Literal>]
    let maximumLength = 100

    let create (raw: string) : Result<ReadingTimeZoneId, ReadingTimeZoneError> =
        if isNull raw then Error ReadingTimeZoneError.BlankTimeZoneId
        else
            let trimmed = raw.Trim()
            if trimmed.Length = 0 then Error ReadingTimeZoneError.BlankTimeZoneId
            elif trimmed.Length > maximumLength then Error ReadingTimeZoneError.TimeZoneIdTooLong
            elif trimmed |> Seq.exists Char.IsControl then Error ReadingTimeZoneError.InvalidTimeZoneId
            else Ok { Value = trimmed }

/// Terminal classification of one Gmail submission attempt.
[<RequireQualifiedAccess>]
type DeliveryStatus =
    | Accepted
    | Uncertain
    | Failed

module DeliveryStatus =
    let toWireString (status: DeliveryStatus) : string =
        match status with
        | DeliveryStatus.Accepted -> "accepted"
        | DeliveryStatus.Uncertain -> "uncertain"
        | DeliveryStatus.Failed -> "failed"

    let ofWireString (value: string) : DeliveryStatus option =
        match value with
        | "accepted" -> Some DeliveryStatus.Accepted
        | "uncertain" -> Some DeliveryStatus.Uncertain
        | "failed" -> Some DeliveryStatus.Failed
        | _ -> None

/// What triggered a delivery attempt.
[<RequireQualifiedAccess>]
type DeliveryTrigger =
    | Manual
    | Scheduled

module DeliveryTrigger =
    let toWireString (trigger: DeliveryTrigger) : string =
        match trigger with
        | DeliveryTrigger.Manual -> "manual"
        | DeliveryTrigger.Scheduled -> "scheduled"

    let ofWireString (value: string) : DeliveryTrigger option =
        match value with
        | "manual" -> Some DeliveryTrigger.Manual
        | "scheduled" -> Some DeliveryTrigger.Scheduled
        | _ -> None

/// Closed outcome of the single Gmail submission of one send action. Nothing
/// in this union carries provider bodies, recipient data, or message content.
[<RequireQualifiedAccess>]
type SendOutcome =
    | AcceptedResponse of messageId: string option
    | CertainRejection of statusCode: int
    | Ambiguous

module SendOutcome =
    [<Literal>]
    let ambiguousErrorCode = "gmail_ambiguous"

    [<Literal>]
    let rejectedErrorCode = "gmail_rejected"

    [<Literal>]
    let authExpiredErrorCode = "gmail_auth_expired"

    /// Maps a closed submission outcome to its terminal `DeliveryStatus` plus
    /// a sanitized error code (research R4): a verified acceptance (HTTP 200
    /// with a message id) is `Accepted`; deterministic 4xx rejections are
    /// `Failed`; everything unverifiable — 200 without an id, 3xx, 408, 5xx,
    /// transport ambiguity, out-of-range codes — is `Uncertain`, because the
    /// message may already have been accepted and must never be auto-retried.
    let classify (outcome: SendOutcome) : DeliveryStatus * string option =
        match outcome with
        | SendOutcome.AcceptedResponse (Some messageId) when not (String.IsNullOrWhiteSpace messageId) ->
            (DeliveryStatus.Accepted, None)
        | SendOutcome.AcceptedResponse _ ->
            (DeliveryStatus.Uncertain, Some ambiguousErrorCode)
        | SendOutcome.CertainRejection 401 ->
            (DeliveryStatus.Failed, Some authExpiredErrorCode)
        | SendOutcome.CertainRejection 408 ->
            (DeliveryStatus.Uncertain, Some ambiguousErrorCode)
        | SendOutcome.CertainRejection statusCode when statusCode >= 400 && statusCode <= 499 ->
            (DeliveryStatus.Failed, Some rejectedErrorCode)
        | SendOutcome.CertainRejection _ ->
            (DeliveryStatus.Uncertain, Some ambiguousErrorCode)
        | SendOutcome.Ambiguous ->
            (DeliveryStatus.Uncertain, Some ambiguousErrorCode)

module SendOutcomeClassifier =
    /// The `classifySendOutcome` entry point named by the data model.
    let classifySendOutcome (outcome: SendOutcome) : DeliveryStatus * string option =
        SendOutcome.classify outcome

/// Stored per-project daily schedule shape (metadata only; the consent
/// snapshot fields are all-or-none, `None` for loopback AI).
/// Sanitized reason why a scheduled tick skipped sending for today.
[<RequireQualifiedAccess>]
type ScheduleSkipReason =
    | EmailNotConnected
    | AiNotConfigured
    | ConsentChanged
    | NoSources

module ScheduleSkipReason =
    let toWire =
        function
        | ScheduleSkipReason.EmailNotConnected -> "email_not_connected"
        | ScheduleSkipReason.AiNotConfigured -> "ai_not_configured"
        | ScheduleSkipReason.ConsentChanged -> "consent_changed"
        | ScheduleSkipReason.NoSources -> "no_sources"

    let tryParse (raw: string) : ScheduleSkipReason option =
        match raw with
        | "email_not_connected" -> Some ScheduleSkipReason.EmailNotConnected
        | "ai_not_configured" -> Some ScheduleSkipReason.AiNotConfigured
        | "consent_changed" -> Some ScheduleSkipReason.ConsentChanged
        | "no_sources" -> Some ScheduleSkipReason.NoSources
        | _ -> None

type EmailReadingSchedule =
    { ProjectId: Guid
      Enabled: bool
      TimeOfDay: string
      TimeZoneId: string
      RecurringAiConsentUtc: DateTimeOffset option
      RecurringAiProviderLabel: string option
      RecurringAiServiceHost: string option
      RecurringAiModel: string option
      LastFiredLocalDate: string option
      LastSkipReason: ScheduleSkipReason option
      CreatedUtc: DateTimeOffset
      UpdatedUtc: DateTimeOffset }

/// Stored per-attempt delivery metadata. Never holds the full recipient,
/// the email/reading body, or provider error text.
type EmailReadingDelivery =
    { Id: Guid
      ProjectId: Guid
      Status: DeliveryStatus
      Trigger: DeliveryTrigger
      AttemptedUtc: DateTimeOffset
      RecipientMasked: string
      SourceDocumentCount: int
      ProviderLabel: string option
      ServiceHost: string option
      Model: string option
      GmailMessageId: string option
      ErrorCode: string option }

/// Where a reading source's text came from.
[<RequireQualifiedAccess>]
type ReadingSourceProvenance =
    | SavedSummary
    | PageText

/// One transient source document handed to the AI composition (and named in
/// the deterministic email framing). `Text` is bounded by the Application
/// budget and is never persisted by F009.
type ReadingSource =
    { DocumentId: Guid
      FileName: string
      Text: string
      Provenance: ReadingSourceProvenance }

/// A composed reading held only in memory to build one email: never persisted.
type ComposedReading =
    { BodyText: string
      SourceCount: int }

/// Pure RFC 2822/2045 `multipart/alternative` message builder (research R2):
/// base64 `text/plain` and `text/html` parts wrapped at 76 chars, an
/// RFC 2047 subject when non-ASCII, CR/LF/control header sanitization, and
/// `WebUtility.HtmlEncode` on every dynamic string in the HTML part.
module Mime =
    [<Literal>]
    let maximumProjectNameLength = 80

    [<Literal>]
    let fallbackBoundary = "LexScholarBoundary"

    let private aiNotice =
        "Aviso: Esta leitura foi gerada com auxílio de inteligência artificial a partir das fontes do projeto e deve ser verificada antes do uso acadêmico."

    let private orEmpty (value: string) : string = if isNull value then "" else value

    let private normalizeNewlines (value: string) : string =
        (orEmpty value).Replace("\r\n", "\n").Replace("\r", "\n")

    let private withoutControls (value: string) : string =
        value |> Seq.filter (fun c -> not (Char.IsControl c)) |> Seq.toArray |> String

    /// Header-safe project name: controls (CR/LF included) stripped, trimmed,
    /// capped at `maximumProjectNameLength` characters.
    let private projectNameForDisplay (raw: string) : string =
        let cleaned = (withoutControls (orEmpty raw)).Trim()
        let capped =
            if cleaned.Length <= maximumProjectNameLength then cleaned
            else cleaned.Substring(0, maximumProjectNameLength)
        // Never leave a dangling high surrogate when the cap splits a pair.
        let capped =
            if capped.Length > 0 && Char.IsHighSurrogate(capped[capped.Length - 1]) then
                capped.Substring(0, capped.Length - 1)
            else capped
        capped.TrimEnd()

    let private isAsciiLetterOrDigit (c: char) =
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')

    /// Boundary-safe token: ASCII letters/digits plus `-`, `_`, `.` only, so a
    /// hostile boundary can never inject headers or break part framing.
    let private sanitizeBoundary (raw: string) : string =
        let cleaned =
            orEmpty raw
            |> Seq.filter (fun c -> isAsciiLetterOrDigit c || c = '-' || c = '_' || c = '.')
            |> Seq.toArray
            |> String
        if String.IsNullOrEmpty cleaned then fallbackBoundary else cleaned

    /// RFC 2047 encoded-words are at most 75 characters: the `=?UTF-8?B?`
    /// prefix plus `?=` suffix leaves 63 base64 chars, i.e. at most 45 raw
    /// UTF-8 bytes per chunk. Chunks break only on UTF-8 codepoint
    /// boundaries (a chunk never ends just before a continuation byte), so
    /// every chunk decodes to valid UTF-8 on its own. Words are joined by
    /// folding whitespace (`\r\n `).
    let private encodeSubject (subject: string) : string =
        if subject |> Seq.forall (fun c -> c < '\u0080') then subject
        else
            let maxBytesPerChunk = 45
            let bytes = Encoding.UTF8.GetBytes subject

            let rec chunksFrom (start: int) : byte array list =
                if start >= bytes.Length then []
                else
                    let mutable take = min maxBytesPerChunk (bytes.Length - start)
                    while
                        take > 0
                        && start + take < bytes.Length
                        && (bytes[start + take] &&& 0xC0uy) = 0x80uy do
                        take <- take - 1
                    bytes[start .. start + take - 1] :: chunksFrom (start + take)

            chunksFrom 0
            |> List.map (fun chunk -> $"=?UTF-8?B?{Convert.ToBase64String chunk}?=")
            |> String.concat "\r\n "

    let private wrapBase64 (text: string) : string =
        let encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes text)
        if encoded.Length = 0 then ""
        else
            [ for start in 0..76..(encoded.Length - 1) ->
                  encoded.Substring(start, min 76 (encoded.Length - start)) ]
            |> String.concat "\r\n"

    /// URL-safe base64 (padding stripped) of the UTF-8 bytes of `value` — the
    /// Gmail API `raw` encoding. `null` encodes to `""`.
    let base64UrlEncodeUtf8 (value: string) : string =
        if isNull value then ""
        else
            Convert.ToBase64String(Encoding.UTF8.GetBytes value)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_')

    /// Alias using the research R2 name.
    let base64UrlEncode (value: string) : string = base64UrlEncodeUtf8 value

    let private plainFileName (source: ReadingSource) : string =
        (withoutControls (orEmpty source.FileName)).Trim()

    let private plainBody
        (projectDisplay: string)
        (readingBodyText: string)
        (sources: ReadingSource list)
        : string =
        let reading = (normalizeNewlines readingBodyText).Trim()
        let projectLine =
            if String.IsNullOrEmpty projectDisplay then "Projeto:" else $"Projeto: {projectDisplay}"
        let sourceLines = sources |> List.map (fun s -> $"- {plainFileName s}")
        [ "Leitura LexScholar"; ""; projectLine; ""; reading; ""; "Fontes utilizadas:" ]
        @ sourceLines
        @ [ ""; aiNotice ]
        |> String.concat "\n"

    let private encodeInlineBold (escaped: string) : string =
        let parts = escaped.Split([| "**" |], StringSplitOptions.None)
        if parts.Length < 3 then escaped
        else
            let builder = StringBuilder()
            for i in 0 .. parts.Length - 1 do
                if i % 2 = 1 && i < parts.Length - 1 then
                    builder.Append("<strong>").Append(parts[i]).Append("</strong>") |> ignore
                else
                    builder.Append(parts[i]) |> ignore
            builder.ToString()

    let private htmlParagraphs (readingBodyText: string) : string list =
        let blocks =
            (normalizeNewlines readingBodyText).Split([| "\n\n" |], StringSplitOptions.RemoveEmptyEntries)
        blocks
        |> Array.choose (fun block ->
            let trimmed = block.Trim()
            if trimmed.Length = 0 then None
            elif trimmed.StartsWith("### ") then
                let content = encodeInlineBold (WebUtility.HtmlEncode(trimmed.Substring(4).Trim()))
                Some $"<h3>{content}</h3>"
            elif trimmed.StartsWith("## ") then
                let content = encodeInlineBold (WebUtility.HtmlEncode(trimmed.Substring(3).Trim()))
                Some $"<h2>{content}</h2>"
            elif trimmed.StartsWith("# ") then
                let content = encodeInlineBold (WebUtility.HtmlEncode(trimmed.Substring(2).Trim()))
                Some $"<h2>{content}</h2>"
            elif trimmed.StartsWith("> ") then
                let quote =
                    trimmed.Split('\n')
                    |> Array.map (fun line ->
                        let l = line.Trim()
                        let body = if l.StartsWith("> ") then l.Substring(2) elif l.StartsWith(">") then l.Substring(1) else l
                        encodeInlineBold (WebUtility.HtmlEncode(body.Trim())))
                    |> String.concat "<br/>"
                Some $"<blockquote style=\"border-left: 3px solid #cbd5e1; padding-left: 12px; color: #334155; margin: 12px 0;\">{quote}</blockquote>"
            else
                let lines = trimmed.Split('\n') |> Array.map _.Trim() |> Array.filter (String.IsNullOrEmpty >> not)
                let allBullets = lines.Length > 0 && lines |> Array.forall (fun l -> l.StartsWith("- ") || l.StartsWith("* "))
                if allBullets then
                    let items =
                        lines
                        |> Array.map (fun l -> $"<li>{encodeInlineBold (WebUtility.HtmlEncode(l.Substring(2).Trim()))}</li>")
                        |> String.concat ""
                    Some $"<ul>{items}</ul>"
                else
                    let encoded =
                        lines
                        |> Array.map (fun l -> encodeInlineBold (WebUtility.HtmlEncode l))
                        |> String.concat "<br/>"
                    Some $"<p>{encoded}</p>")
        |> Array.toList

    let private htmlFileName (source: ReadingSource) : string =
        (WebUtility.HtmlEncode(normalizeNewlines source.FileName)).Replace("\n", "<br/>")

    let private htmlBody
        (projectDisplay: string)
        (readingBodyText: string)
        (sources: ReadingSource list)
        : string =
        let projectParagraph =
            if String.IsNullOrEmpty projectDisplay then []
            else [ $"<p><strong>Projeto:</strong> {WebUtility.HtmlEncode projectDisplay}</p>" ]
        let sourceItems = sources |> List.map (fun s -> $"<li>{htmlFileName s}</li>")
        [ "<!DOCTYPE html>"
          "<html lang=\"pt-BR\">"
          "<head>"
          "<meta charset=\"utf-8\">"
          "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
          "<title>Leitura LexScholar</title>"
          "</head>"
          "<body style=\"font-family: Arial, sans-serif; line-height: 1.6; margin: 16px; color: #111111;\">"
          "<h1>Leitura LexScholar</h1>" ]
        @ projectParagraph
        @ htmlParagraphs readingBodyText
        @ [ "<h2>Fontes utilizadas</h2>"; "<ul>" ]
        @ sourceItems
        @ [ "</ul>"; $"<p><em>{aiNotice}</em></p>"; "</body>"; "</html>" ]
        |> String.concat "\n"

    /// Header-safe recipient: a `RecipientEmail` built directly (bypassing
    /// `RecipientEmail.create`) can still carry CR/LF/control/whitespace, so
    /// strip every such character before it reaches a header line. Validated
    /// addresses pass through unchanged.
    let private recipientForHeader (recipient: RecipientEmail) : string =
        if isNull (box recipient) then ""
        else
            (orEmpty recipient.Value)
            |> Seq.filter (fun c -> not (Char.IsWhiteSpace c) && not (Char.IsControl c))
            |> Seq.toArray
            |> String

    /// Builds the full message text. The caller injects a fresh boundary per
    /// send; `To` is the (defensively sanitized) validated recipient, and no
    /// `From` is set here (Gmail applies the authenticated sender). Every
    /// dynamic string is header-sanitized or HTML-encoded.
    let buildMessage
        (boundary: string)
        (recipient: RecipientEmail)
        (projectName: string)
        (bodyText: string)
        (sources: ReadingSource list)
        : string =
        let safeBoundary = sanitizeBoundary boundary
        let projectDisplay = projectNameForDisplay projectName
        let subject =
            if String.IsNullOrEmpty projectDisplay then "Leitura LexScholar"
            else $"Leitura LexScholar: {projectDisplay}"
        let safeSources = if isNull (box sources) then [] else sources
        let plain = plainBody projectDisplay bodyText safeSources
        let html = htmlBody projectDisplay bodyText safeSources
        [ $"To: {recipientForHeader recipient}"
          $"Subject: {encodeSubject subject}"
          "MIME-Version: 1.0"
          $"Content-Type: multipart/alternative; boundary=\"{safeBoundary}\""
          ""
          $"--{safeBoundary}"
          "Content-Type: text/plain; charset=utf-8"
          "Content-Transfer-Encoding: base64"
          ""
          wrapBase64 plain
          $"--{safeBoundary}"
          "Content-Type: text/html; charset=utf-8"
          "Content-Transfer-Encoding: base64"
          ""
          wrapBase64 html
          $"--{safeBoundary}--"
          "" ]
        |> String.concat "\r\n"

    let private coverPlainBody
        (projectDisplay: string)
        (pdfFileName: string)
        (sources: ReadingSource list)
        : string =
        let projectLine =
            if String.IsNullOrEmpty projectDisplay then "do seu projeto"
            else $"do projeto \"{projectDisplay}\""
        let sourceLines =
            if sources.IsEmpty then []
            else
                "" :: "Fontes consideradas:" :: (sources |> List.map (fun s -> $"- {plainFileName s}"))
        [ "Olá!"
          ""
          $"Aqui está a sua leitura diária {projectLine}."
          ""
          $"O texto completo (estimado em 10 a 15 minutos de leitura) segue anexado neste e-mail no arquivo {pdfFileName}, formatado em PDF para facilitar a leitura e o arquivamento." ]
        @ sourceLines
        @ [ ""; "Boa leitura!"; "LexScholar"; ""; aiNotice ]
        |> String.concat "\n"

    let private coverHtmlBody
        (projectDisplay: string)
        (pdfFileName: string)
        (sources: ReadingSource list)
        : string =
        let projectHtml =
            if String.IsNullOrEmpty projectDisplay then "do seu projeto"
            else $"do projeto <strong>{WebUtility.HtmlEncode projectDisplay}</strong>"
        let sourceSection =
            if sources.IsEmpty then []
            else
                let items = sources |> List.map (fun s -> $"<li>{htmlFileName s}</li>")
                [ "<h2 style=\"font-size: 15px; margin: 20px 0 8px; color: #0e6e80;\">Fontes consideradas</h2>"; "<ul style=\"margin: 0; padding-left: 20px;\">" ]
                @ items
                @ [ "</ul>" ]
        [ "<!DOCTYPE html>"
          "<html lang=\"pt-BR\">"
          "<head>"
          "<meta charset=\"utf-8\">"
          "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
          "<title>Leitura LexScholar</title>"
          "</head>"
          "<body style=\"font-family: Arial, sans-serif; line-height: 1.6; margin: 0; padding: 24px; color: #1f2328; background: #f6f6f3;\">"
          "<div style=\"max-width: 560px; margin: 0 auto; background: #ffffff; border: 1px solid #e3e3de; border-radius: 10px; padding: 24px;\">"
          "<h1 style=\"font-size: 18px; margin: 0 0 12px; color: #0e6e80;\">Leitura diária LexScholar</h1>"
          "<p style=\"margin: 0 0 12px;\">Olá!</p>"
          $"<p style=\"margin: 0 0 12px;\">Aqui está a sua leitura diária {projectHtml}.</p>"
          $"<p style=\"margin: 0 0 16px;\">O texto completo (estimado em 10 a 15 minutos de leitura) segue anexado neste e-mail no arquivo <strong>{WebUtility.HtmlEncode pdfFileName}</strong>, formatado em PDF para facilitar a leitura e o arquivamento.</p>" ]
        @ sourceSection
        @ [ "<p style=\"margin: 20px 0 4px;\">Boa leitura,<br/><strong>LexScholar</strong></p>"
            $"<p style=\"margin: 16px 0 0; font-size: 12px; color: #5b6470;\"><em>{aiNotice}</em></p>"
            "</div>"
            "</body>"
            "</html>" ]
        |> String.concat "\n"

    /// Builds a `multipart/mixed` message with a short cover note in plain/HTML
    /// plus the full Markdown-converted PDF reading attached as base64.
    /// Falls back to `buildMessage` (inline reading) only when `pdfBytes` is empty.
    let buildMessageWithPdf
        (boundary: string)
        (recipient: RecipientEmail)
        (projectName: string)
        (bodyText: string)
        (sources: ReadingSource list)
        (pdfBytes: byte array option)
        (pdfFileName: string)
        : string =
        match pdfBytes with
        | Some bytes when bytes.Length > 0 ->
            let safeBoundary = sanitizeBoundary boundary
            let altBoundary = sanitizeBoundary (boundary + "-alt")
            let projectDisplay = projectNameForDisplay projectName
            let subject =
                if String.IsNullOrEmpty projectDisplay then "Leitura diária LexScholar"
                else $"Leitura diária LexScholar — {projectDisplay}"
            let safeSources = if isNull (box sources) then [] else sources
            let safePdfName =
                let cleaned =
                    (withoutControls (orEmpty pdfFileName)).Trim()
                    |> Seq.filter (fun c -> isAsciiLetterOrDigit c || c = '-' || c = '_' || c = '.')
                    |> Seq.toArray
                    |> String
                if String.IsNullOrEmpty cleaned then "leitura-lexscholar.pdf" else cleaned
            let plain = coverPlainBody projectDisplay safePdfName safeSources
            let html = coverHtmlBody projectDisplay safePdfName safeSources
            let wrappedPdf =
                let encoded = Convert.ToBase64String bytes
                [ for start in 0..76..(encoded.Length - 1) ->
                      encoded.Substring(start, min 76 (encoded.Length - start)) ]
                |> String.concat "\r\n"
            [ $"To: {recipientForHeader recipient}"
              $"Subject: {encodeSubject subject}"
              "MIME-Version: 1.0"
              $"Content-Type: multipart/mixed; boundary=\"{safeBoundary}\""
              ""
              $"--{safeBoundary}"
              $"Content-Type: multipart/alternative; boundary=\"{altBoundary}\""
              ""
              $"--{altBoundary}"
              "Content-Type: text/plain; charset=utf-8"
              "Content-Transfer-Encoding: base64"
              ""
              wrapBase64 plain
              $"--{altBoundary}"
              "Content-Type: text/html; charset=utf-8"
              "Content-Transfer-Encoding: base64"
              ""
              wrapBase64 html
              $"--{altBoundary}--"
              $"--{safeBoundary}"
              $"Content-Type: application/pdf; name=\"{safePdfName}\""
              "Content-Transfer-Encoding: base64"
              $"Content-Disposition: attachment; filename=\"{safePdfName}\""
              ""
              wrappedPdf
              $"--{safeBoundary}--"
              "" ]
            |> String.concat "\r\n"
        | _ -> buildMessage boundary recipient projectName bodyText sources

/// PT-BR grounding prompt for the composed reading, in the `(role, content)`
/// shape of F011 `QaPrompt.buildMessages`. The 1,500–2,250-word target is
/// prompt guidance for an about 10–15 minute reading, not a hard reject.
module ReadingPrompt =
    [<Literal>]
    let maximumManuscriptCharacters = 12_000

    let private provenanceLabel (provenance: ReadingSourceProvenance) : string =
        match provenance with
        | ReadingSourceProvenance.SavedSummary -> "resumo salvo"
        | ReadingSourceProvenance.PageText -> "texto das páginas do PDF"

    let rec private flattenTab (sb: StringBuilder) (tab: GoogleDocTab) =
        if not (String.IsNullOrWhiteSpace tab.Title) then
            sb.AppendLine($"## {tab.Title.Trim()}") |> ignore
        for block in tab.Blocks do
            match block with
            | GoogleDocBlock.Heading (level, text) ->
                let hashes = String('#', min 4 (max 1 level))
                sb.AppendLine($"{hashes} {text.Trim()}") |> ignore
            | GoogleDocBlock.Paragraph text ->
                if not (String.IsNullOrWhiteSpace text) then sb.AppendLine(text.Trim()) |> ignore
            | GoogleDocBlock.ListItem (_, text) ->
                if not (String.IsNullOrWhiteSpace text) then sb.AppendLine($"- {text.Trim()}") |> ignore
            | GoogleDocBlock.Table rows ->
                for row in rows do
                    sb.AppendLine(String.concat " | " row) |> ignore
        for child in tab.ChildTabs do
            flattenTab sb child

    /// Flattens a live Google Doc in memory into a bounded plain-text outline/draft.
    /// Never persists anything to disk.
    let flattenManuscript (doc: GoogleDocContent) : string option =
        let sb = StringBuilder()
        if not (String.IsNullOrWhiteSpace doc.Title) then
            sb.AppendLine($"# {doc.Title.Trim()}") |> ignore
        for tab in doc.Tabs do
            flattenTab sb tab
        let raw = sb.ToString().Trim()
        if String.IsNullOrWhiteSpace raw then None
        elif raw.Length <= maximumManuscriptCharacters then Some raw
        else Some (raw.Substring(0, maximumManuscriptCharacters))

    let buildMessagesWithManuscript (manuscript: string option) (sources: ReadingSource list) : (string * string) list =
        let system =
            String.concat
                "\n"
                [ "Você é um assistente de pesquisa. Escreva SOMENTE em português brasileiro (Brasil), qualquer que seja o idioma das fontes fornecidas."
                  "NÃO faça um resumo geral de toda a lista de referências. Escolha UM subtema coerente (ou no máximo 2 a 3 temas muito próximos) e aprofunde apenas as fontes relevantes para ele."
                  "Quando o texto atual do pesquisador for fornecido, leia-o com atenção e escolha o foco mais útil agora: por exemplo, uma seção incompleta ou superficial que merece aprofundamento, um ângulo ou lacuna ausente, ou contrapontos e evidências que dialoguem diretamente com o rascunho."
                  "Escreva uma leitura focada, contínua e autossuficiente de aproximadamente 10 a 15 minutos (cerca de 1.500–2.250 palavras)."
                  "Formate a saída em Markdown limpo (sem HTML): um título com `#`, subtema e seções com `##` ou `###`, parágrafos curtos, listas com `- ` quando útil, `**negrito**` para destaques e `> ` para citações ou sínteses."
                  "Baseie-se SOMENTE nas fontes numeradas fornecidas nesta mensagem; nunca invente fatos, documentos, citações ou números de página."
                  "Cite as fontes no texto como [nome do arquivo, p. N] quando a página estiver identificada na fonte; quando a página não estiver identificada, cite apenas [nome do arquivo]."
                  "Se a evidência estiver ausente, ambígua ou conflitante, declare isso explicitamente na leitura em vez de preencher a lacuna."
                  "Não apresente a leitura como texto do pesquisador: ela é uma síntese gerada com auxílio de inteligência artificial a partir das fontes." ]

        let safeSources =
            if isNull (box sources) then [] else sources

        let sourceBlock =
            safeSources
            |> List.mapi (fun index source ->
                let fileName = if isNull source.FileName then "" else source.FileName
                let text = if isNull source.Text then "" else source.Text
                $"[{index + 1}] ({fileName}) — {provenanceLabel source.Provenance}\n{text}")
            |> String.concat "\n\n"

        let manuscriptSection =
            match manuscript with
            | Some text when not (String.IsNullOrWhiteSpace text) ->
                $"Texto atual do pesquisador (rascunho vivo, para orientar o foco — não trate como fonte externa):\n{text.Trim()}\n\n"
            | _ -> ""

        let user =
            if String.IsNullOrEmpty sourceBlock then $"{manuscriptSection}Fontes:\n(nenhuma fonte fornecida)"
            else $"{manuscriptSection}Fontes:\n{sourceBlock}"

        [ "system", system; "user", user ]

    let buildMessages (sources: ReadingSource list) : (string * string) list =
        buildMessagesWithManuscript None sources
