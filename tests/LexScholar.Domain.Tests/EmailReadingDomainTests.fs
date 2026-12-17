module LexScholar.Domain.Tests.EmailReadingDomainTests

open System
open System.Text
open LexScholar.Domain
open Xunit

let private docA = Guid "11111111-2222-3333-4444-555555555555"
let private docB = Guid "66666666-7777-8888-9999-aaaaaaaaaaaa"

let private testRecipient : RecipientEmail = { Value = "pesquisador@exemplo.org" }

let private source documentId fileName text provenance : ReadingSource =
    { DocumentId = documentId
      FileName = fileName
      Text = text
      Provenance = provenance }

let private containsIgnoreCase (needle: string) (haystack: string) =
    haystack.Contains(needle, StringComparison.OrdinalIgnoreCase)

let private recipientOk (value: string) : Result<RecipientEmail, RecipientValidationError> =
    Ok { Value = value }

let private timeOfDayOk (value: string) : Result<ReadingTimeOfDay, ReadingTimeOfDayError> =
    Ok { Value = value }

let private timeZoneOk (value: string) : Result<ReadingTimeZoneId, ReadingTimeZoneError> =
    Ok { Value = value }

/// Decodes the base64 body of the `index`-th MIME part (0 = plain, 1 = html)
/// of a message built with the given fixed boundary, back to UTF-8 text.
let private decodePart (boundary: string) (index: int) (message: string) : string =
    let marker = $"--{boundary}"
    let segments = message.Split([| marker |], StringSplitOptions.None)
    // segments.[0] = headers, segments.[1] = plain part, segments.[2] = html part
    let part = segments[index + 1]
    let afterBlankLine = part.Substring(part.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)
    let base64 = afterBlankLine.Replace("\r\n", "").Replace("\n", "").Trim()
    Encoding.UTF8.GetString(Convert.FromBase64String(base64))

let private rawLines (message: string) : string array =
    message.Split([| "\r\n" |], StringSplitOptions.None)

let private headerLines (message: string) : string array =
    let headers = message.Substring(0, message.IndexOf("\r\n\r\n", StringComparison.Ordinal))
    headers.Split([| "\r\n" |], StringSplitOptions.None)

[<Fact; Trait("Task", "T001")>]
let ``GmailSendScope is the literal gmail.send scope and only that scope qualifies`` () =
    Assert.Equal("https://www.googleapis.com/auth/gmail.send", GmailSendScope.value)
    Assert.True(GmailSendScope.hasSendScope "https://www.googleapis.com/auth/gmail.send")
    Assert.True(GmailSendScope.hasSendScope "openid https://www.googleapis.com/auth/gmail.send")
    Assert.False(GmailSendScope.hasSendScope "https://www.googleapis.com/auth/documents.readonly")
    Assert.False(GmailSendScope.hasSendScope "")
    Assert.False(GmailSendScope.hasSendScope null)
    Assert.False(GmailSendScope.hasSendScope "https://www.googleapis.com/auth/gmail.send.evil")

[<Fact; Trait("Task", "T001")>]
let ``RecipientEmail create trims and accepts valid addresses up to 254 chars`` () =
    Assert.Equal(
        recipientOk "pesquisador@exemplo.org",
        RecipientEmail.create "  pesquisador@exemplo.org  ")
    Assert.Equal(recipientOk "a@ex.co", RecipientEmail.create "a@ex.co")
    let local100 = String('a', 100)
    let domain153 = String('b', 149) + ".com"
    let exactly254 = $"{local100}@{domain153}"
    Assert.Equal(254, exactly254.Length)
    Assert.Equal(recipientOk exactly254, RecipientEmail.create exactly254)

[<Fact; Trait("Task", "T001")>]
let ``RecipientEmail create rejects blank, overlong, and malformed addresses`` () =
    Assert.Equal(Error RecipientValidationError.BlankRecipient, RecipientEmail.create null)
    Assert.Equal(Error RecipientValidationError.BlankRecipient, RecipientEmail.create "")
    Assert.Equal(Error RecipientValidationError.BlankRecipient, RecipientEmail.create "   \t ")
    let local101 = String('a', 101)
    let domain153 = String('b', 149) + ".com"
    Assert.Equal(
        Error RecipientValidationError.RecipientTooLong,
        RecipientEmail.create $"{local101}@{domain153}")
    for invalid in
        [ "sem-arroba.exemplo.org"
          "dois@@exemplo.org"
          "a@b@exemplo.org"
          "@exemplo.org"
          "pesquisador@"
          "pesquisador@exemplo"
          "pesquisador@.exemplo.org"
          "pesquisador@exemplo.org."
          "pesquisador@exemplo..org"
          "pes quisa@exemplo.org"
          "pesquisador@exe mplo.org"
          "pesquisador\t@exemplo.org"
          "pesquisador@exemplo.org\r\nBcc: vitima@exemplo.org"
          "pesquisador@exemplo.org\u0001" ] do
        Assert.Equal(
            Error RecipientValidationError.InvalidRecipient,
            RecipientEmail.create invalid)

[<Fact; Trait("Task", "T001")>]
let ``maskRecipient keeps only the first local character and never the full local part`` () =
    Assert.Equal("p***@exemplo.org", RecipientEmail.maskRecipient "pesquisador@exemplo.org")
    Assert.Equal("p***@exemplo.org", RecipientEmail.maskRecipient "  pesquisador@exemplo.org ")
    Assert.Equal("***@exemplo.org", RecipientEmail.maskRecipient "a@exemplo.org")
    Assert.Equal("a***@ex.co", RecipientEmail.maskRecipient "ab@ex.co")
    Assert.False((RecipientEmail.maskRecipient "pesquisador@exemplo.org").Contains("pesquisador"))
    Assert.Equal("***", RecipientEmail.maskRecipient null)
    Assert.Equal("***", RecipientEmail.maskRecipient "")
    Assert.Equal("***", RecipientEmail.maskRecipient "sem-arroba")
    Assert.Equal("***", RecipientEmail.maskRecipient "a@@exemplo.org")
    let typed = RecipientEmail.create "pesquisador@exemplo.org" |> function Ok e -> e | Error _ -> failwith "valid"
    Assert.Equal("p***@exemplo.org", RecipientEmail.mask typed)

[<Fact; Trait("Task", "T001")>]
let ``ReadingTimeOfDay create accepts only strict HH MM values`` () =
    for valid in [ "00:00"; "07:30"; "09:05"; "12:00"; "23:59" ] do
        Assert.Equal(timeOfDayOk valid, ReadingTimeOfDay.create valid)
    for invalid in
        [ null; ""; "7:30"; "07:3"; "24:00"; "12:60"; "23:60"; "ab:cd"; "07-30"
          " 07:30"; "07:30 "; "0700"; "07:300"; "007:30"; "07:30:00"; "-1:00"; "07:3a" ] do
        Assert.Equal(
            Error ReadingTimeOfDayError.InvalidTimeOfDay,
            ReadingTimeOfDay.create invalid)

[<Fact; Trait("Task", "T001")>]
let ``ReadingTimeZoneId create trims and bounds length without rejecting spaces`` () =
    Assert.Equal(
        timeZoneOk "America/Sao_Paulo",
        ReadingTimeZoneId.create "  America/Sao_Paulo  ")
    Assert.Equal(
        timeZoneOk "Eastern Standard Time",
        ReadingTimeZoneId.create "Eastern Standard Time")
    let exactly100 = String('z', 100)
    Assert.Equal(timeZoneOk exactly100, ReadingTimeZoneId.create exactly100)
    Assert.Equal(100, ReadingTimeZoneId.maximumLength)
    Assert.Equal(Error ReadingTimeZoneError.BlankTimeZoneId, ReadingTimeZoneId.create null)
    Assert.Equal(Error ReadingTimeZoneError.BlankTimeZoneId, ReadingTimeZoneId.create "   ")
    Assert.Equal(
        Error ReadingTimeZoneError.TimeZoneIdTooLong,
        ReadingTimeZoneId.create (String('z', 101)))
    Assert.Equal(
        Error ReadingTimeZoneError.InvalidTimeZoneId,
        ReadingTimeZoneId.create "America/Sao_Paulo\r\nInjected: 1")
    Assert.Equal(
        Error ReadingTimeZoneError.InvalidTimeZoneId,
        ReadingTimeZoneId.create "Zona\u0001Invalida")

[<Fact; Trait("Task", "T001")>]
let ``DeliveryStatus and DeliveryTrigger serialize to exact wire strings`` () =
    Assert.Equal("accepted", DeliveryStatus.toWireString DeliveryStatus.Accepted)
    Assert.Equal("uncertain", DeliveryStatus.toWireString DeliveryStatus.Uncertain)
    Assert.Equal("failed", DeliveryStatus.toWireString DeliveryStatus.Failed)
    Assert.Equal(Some DeliveryStatus.Accepted, DeliveryStatus.ofWireString "accepted")
    Assert.Equal(Some DeliveryStatus.Uncertain, DeliveryStatus.ofWireString "uncertain")
    Assert.Equal(Some DeliveryStatus.Failed, DeliveryStatus.ofWireString "failed")
    Assert.Equal(None, DeliveryStatus.ofWireString "Accepted")
    Assert.Equal(None, DeliveryStatus.ofWireString "")
    Assert.Equal(None, DeliveryStatus.ofWireString null)
    Assert.Equal(None, DeliveryStatus.ofWireString "delivered")
    Assert.Equal("manual", DeliveryTrigger.toWireString DeliveryTrigger.Manual)
    Assert.Equal("scheduled", DeliveryTrigger.toWireString DeliveryTrigger.Scheduled)
    Assert.Equal(Some DeliveryTrigger.Manual, DeliveryTrigger.ofWireString "manual")
    Assert.Equal(Some DeliveryTrigger.Scheduled, DeliveryTrigger.ofWireString "scheduled")
    Assert.Equal(None, DeliveryTrigger.ofWireString "Manual")
    Assert.Equal(None, DeliveryTrigger.ofWireString null)

[<Fact; Trait("Task", "T001")>]
let ``classifySendOutcome maps a verified acceptance with message id to accepted`` () =
    Assert.Equal(
        (DeliveryStatus.Accepted, None),
        SendOutcomeClassifier.classifySendOutcome (SendOutcome.AcceptedResponse (Some "18f1a2b3c4d5")))
    Assert.Equal(
        (DeliveryStatus.Accepted, None),
        SendOutcome.classify (SendOutcome.AcceptedResponse (Some "msg-1")))

[<Fact; Trait("Task", "T001")>]
let ``classifySendOutcome maps unverifiable success and ambiguity to uncertain`` () =
    Assert.Equal(
        (DeliveryStatus.Uncertain, Some "gmail_ambiguous"),
        SendOutcomeClassifier.classifySendOutcome (SendOutcome.AcceptedResponse None))
    Assert.Equal(
        (DeliveryStatus.Uncertain, Some "gmail_ambiguous"),
        SendOutcomeClassifier.classifySendOutcome (SendOutcome.AcceptedResponse (Some "   ")))
    Assert.Equal(
        (DeliveryStatus.Uncertain, Some "gmail_ambiguous"),
        SendOutcomeClassifier.classifySendOutcome SendOutcome.Ambiguous)

[<Fact; Trait("Task", "T001")>]
let ``classifySendOutcome maps deterministic 4xx rejections to failed`` () =
    for code in [ 400; 403; 404; 409; 410; 418; 422; 429 ] do
        Assert.Equal(
            (DeliveryStatus.Failed, Some "gmail_rejected"),
            SendOutcomeClassifier.classifySendOutcome (SendOutcome.CertainRejection code))
    Assert.Equal(
        (DeliveryStatus.Failed, Some "gmail_auth_expired"),
        SendOutcomeClassifier.classifySendOutcome (SendOutcome.CertainRejection 401))

[<Fact; Trait("Task", "T001")>]
let ``classifySendOutcome maps 3xx 5xx timeout-like and out-of-range codes to uncertain`` () =
    for code in [ 0; 100; 200; 204; 301; 302; 307; 408; 500; 502; 503; 599; 999 ] do
        Assert.Equal(
            (DeliveryStatus.Uncertain, Some "gmail_ambiguous"),
            SendOutcomeClassifier.classifySendOutcome (SendOutcome.CertainRejection code))

[<Fact; Trait("Task", "T001")>]
let ``EmailReadingSchedule EmailReadingDelivery ReadingSource and ComposedReading hold stored shapes`` () =
    let now = DateTimeOffset.Parse "2026-12-15T12:00:00Z"
    let schedule: EmailReadingSchedule =
        { ProjectId = docA
          Enabled = true
          TimeOfDay = "07:30"
          TimeZoneId = "America/Sao_Paulo"
          RecurringAiConsentUtc = Some now
          RecurringAiProviderLabel = Some "Gemini"
          RecurringAiServiceHost = Some "generativelanguage.googleapis.com"
          RecurringAiModel = Some "gemini-test"
          LastFiredLocalDate = Some "2026-12-15"
          LastSkipReason = Some ScheduleSkipReason.ConsentChanged
          CreatedUtc = now
          UpdatedUtc = now }
    Assert.Equal(docA, schedule.ProjectId)
    Assert.True(schedule.Enabled)
    Assert.Equal("07:30", schedule.TimeOfDay)
    Assert.Equal(Some "2026-12-15", schedule.LastFiredLocalDate)
    Assert.Equal(Some ScheduleSkipReason.ConsentChanged, schedule.LastSkipReason)
    Assert.Equal("consent_changed", ScheduleSkipReason.toWire ScheduleSkipReason.ConsentChanged)
    Assert.Equal(Some ScheduleSkipReason.EmailNotConnected, ScheduleSkipReason.tryParse "email_not_connected")
    Assert.Equal(None, ScheduleSkipReason.tryParse "unknown")

    let delivery: EmailReadingDelivery =
        { Id = Guid "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
          ProjectId = docA
          Status = DeliveryStatus.Accepted
          Trigger = DeliveryTrigger.Scheduled
          AttemptedUtc = now
          RecipientMasked = "p***@exemplo.org"
          SourceDocumentCount = 2
          ProviderLabel = Some "Gemini"
          ServiceHost = Some "generativelanguage.googleapis.com"
          Model = Some "gemini-test"
          GmailMessageId = Some "msg-1"
          ErrorCode = None }
    Assert.Equal(DeliveryStatus.Accepted, delivery.Status)
    Assert.Equal(DeliveryTrigger.Scheduled, delivery.Trigger)
    Assert.Equal(2, delivery.SourceDocumentCount)
    Assert.Equal(Some "msg-1", delivery.GmailMessageId)
    Assert.Equal(None, delivery.ErrorCode)

    let readingSource: ReadingSource =
        source docA "lei.pdf" "Texto da fonte" ReadingSourceProvenance.SavedSummary
    Assert.Equal(ReadingSourceProvenance.SavedSummary, readingSource.Provenance)
    Assert.Equal(
        ReadingSourceProvenance.PageText,
        (source docB "edital.pdf" "Páginas" ReadingSourceProvenance.PageText).Provenance)

    let composed: ComposedReading = { BodyText = "Leitura completa."; SourceCount = 2 }
    Assert.Equal("Leitura completa.", composed.BodyText)
    Assert.Equal(2, composed.SourceCount)

[<Fact; Trait("Task", "T001")>]
let ``Mime base64UrlEncodeUtf8 is URL-safe unpadded and round-trips UTF-8`` () =
    Assert.Equal("", Mime.base64UrlEncodeUtf8 "")
    Assert.Equal("", Mime.base64UrlEncodeUtf8 null)
    Assert.Equal("aGVsbG8", Mime.base64UrlEncodeUtf8 "hello")
    Assert.Equal("Pz8_", Mime.base64UrlEncodeUtf8 "???")
    Assert.Equal("Pj4-", Mime.base64UrlEncodeUtf8 ">>>")
    for value in [ "Leitura LexScholar"; "ação e coração"; "✓ 👍 leitura" ] do
        let encoded = Mime.base64UrlEncodeUtf8 value
        Assert.False(encoded.Contains('+'))
        Assert.False(encoded.Contains('/'))
        Assert.False(encoded.Contains('='))
        let padded = encoded.Replace('-', '+').Replace('_', '/')
        let padded = padded + String('=', (4 - padded.Length % 4) % 4)
        Assert.Equal(value, Encoding.UTF8.GetString(Convert.FromBase64String(padded)))

let private expectedGoldenPlain =
    "Leitura LexScholar\n"
    + "\n"
    + "Projeto: Projeto X\n"
    + "\n"
    + "Primeiro parágrafo.\n"
    + "\n"
    + "Segundo parágrafo.\n"
    + "\n"
    + "Fontes utilizadas:\n"
    + "- lei.pdf\n"
    + "\n"
    + "Aviso: Esta leitura foi gerada com auxílio de inteligência artificial a partir das fontes do projeto e deve ser verificada antes do uso acadêmico."

let private expectedGoldenHtml =
    "<!DOCTYPE html>\n"
    + "<html lang=\"pt-BR\">\n"
    + "<head>\n"
    + "<meta charset=\"utf-8\">\n"
    + "<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n"
    + "<title>Leitura LexScholar</title>\n"
    + "</head>\n"
    + "<body style=\"font-family: Arial, sans-serif; line-height: 1.6; margin: 16px; color: #111111;\">\n"
    + "<h1>Leitura LexScholar</h1>\n"
    + "<p><strong>Projeto:</strong> Projeto X</p>\n"
    + "<p>Primeiro par&#225;grafo.</p>\n"
    + "<p>Segundo par&#225;grafo.</p>\n"
    + "<h2>Fontes utilizadas</h2>\n"
    + "<ul>\n"
    + "<li>lei.pdf</li>\n"
    + "</ul>\n"
    + "<p><em>Aviso: Esta leitura foi gerada com auxílio de inteligência artificial a partir das fontes do projeto e deve ser verificada antes do uso acadêmico.</em></p>\n"
    + "</body>\n"
    + "</html>"

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage matches the golden message for a fixed boundary`` () =
    let sources = [ source docA "lei.pdf" "Texto ignorado no MIME" ReadingSourceProvenance.SavedSummary ]
    let message =
        Mime.buildMessage "test-boundary" testRecipient "Projeto X" "Primeiro parágrafo.\n\nSegundo parágrafo." sources
    // Golden structure: exact headers, boundary framing, and closing delimiter.
    Assert.Equal<string array>(
        [| "To: pesquisador@exemplo.org"
           "Subject: Leitura LexScholar: Projeto X"
           "MIME-Version: 1.0"
           "Content-Type: multipart/alternative; boundary=\"test-boundary\"" |],
        headerLines message)
    Assert.True(message.StartsWith("To: pesquisador@exemplo.org\r\n", StringComparison.Ordinal), message)
    Assert.True(message.Contains("\r\n--test-boundary\r\n"), message)
    Assert.True(message.EndsWith("--test-boundary--\r\n"), message)
    // Golden decoded bodies: exact plain-text and HTML parts for the fixture.
    Assert.Equal(expectedGoldenPlain, decodePart "test-boundary" 0 message)
    Assert.Equal(expectedGoldenHtml, decodePart "test-boundary" 1 message)
    // Golden encoding: parts are standard base64 of the UTF-8 bodies, wrapped at 76.
    Assert.Contains(
        Convert.ToBase64String(Encoding.UTF8.GetBytes expectedGoldenPlain).Substring(0, 76),
        message)
    Assert.Contains(
        Convert.ToBase64String(Encoding.UTF8.GetBytes expectedGoldenHtml).Substring(0, 76),
        message)

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage plain part carries reading sources and AI notice`` () =
    let sources =
        [ source docA "lei.pdf" "texto" ReadingSourceProvenance.SavedSummary
          source docB "edital.pdf" "texto" ReadingSourceProvenance.PageText ]
    let message = Mime.buildMessage "test-boundary" testRecipient "Projeto X" "Uma leitura de exemplo." sources
    let plain = decodePart "test-boundary" 0 message
    Assert.True(plain.Contains("Uma leitura de exemplo."), plain)
    Assert.True(plain.Contains("Projeto X"), plain)
    Assert.True(plain.Contains("- lei.pdf"), plain)
    Assert.True(plain.Contains("- edital.pdf"), plain)
    Assert.True(containsIgnoreCase "inteligência artificial" plain, plain)
    let html = decodePart "test-boundary" 1 message
    Assert.True(html.Contains("<p>Uma leitura de exemplo.</p>"), html)
    Assert.True(html.Contains("<li>lei.pdf</li>"), html)
    Assert.True(html.Contains("<li>edital.pdf</li>"), html)
    Assert.True(containsIgnoreCase "inteligência artificial" html, html)

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage HTML-encodes every dynamic string`` () =
    let sources =
        [ source docA "<script>alert(1)</script>.pdf" "texto" ReadingSourceProvenance.SavedSummary ]
    let message =
        Mime.buildMessage "test-boundary" testRecipient "Projeto <b>X</b>" "<script>alert('x')</script>\n\n<b>negrito</b> & \"aspas\"" sources
    let html = decodePart "test-boundary" 1 message
    Assert.False(html.Contains("<script>alert('x')</script>"), html)
    Assert.False(html.Contains("<script>alert(1)</script>"), html)
    Assert.False(html.Contains("<b>negrito</b>"), html)
    Assert.False(html.Contains("<b>X</b>"), html)
    Assert.True(html.Contains("&lt;script&gt;alert(&#39;x&#39;)&lt;/script&gt;"), html)
    Assert.True(html.Contains("&lt;b&gt;negrito&lt;/b&gt; &amp; &quot;aspas&quot;"), html)
    Assert.True(html.Contains("Projeto &lt;b&gt;X&lt;/b&gt;"), html)
    Assert.True(html.Contains("&lt;script&gt;alert(1)&lt;/script&gt;.pdf"), html)

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage prevents header injection through name reading and boundary`` () =
    let sources = [ source docA "lei.pdf" "texto" ReadingSourceProvenance.SavedSummary ]
    let message =
        Mime.buildMessage
            "bad\"boundary\r\nInjected-Header: 1"
            testRecipient
            "Projeto\r\nBcc: vitima@exemplo.org\nX-Injected: 1\u0001"
            "Leitura\r\n\r\n--test-boundary\r\ninjetado"
            sources
    let headers = headerLines message
    Assert.Equal(4, headers.Length)
    Assert.Equal("To: pesquisador@exemplo.org", headers[0])
    Assert.True(headers[1].StartsWith("Subject: ", StringComparison.Ordinal), headers[1])
    Assert.False(message.Contains("\r\nBcc:"), message)
    Assert.False(message.Contains("\r\nX-Injected:"), message)
    Assert.False(message.Contains("\r\nInjected-Header:"), message)
    Assert.False(headers[1].Contains('\u0001'), headers[1])
    // The injected boundary line in the body is base64 payload, never structure.
    let plain = decodePart "badboundaryInjected-Header1" 0 message
    Assert.True(plain.Contains("--test-boundary"), plain)

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage RFC2047-encodes non-ASCII subjects and keeps ASCII literal`` () =
    let message = Mime.buildMessage "test-boundary" testRecipient "Leitura Ação" "Corpo." []
    let subject = headerLines(message)[1]
    let expectedSubject =
        "Leitura LexScholar: Leitura Ação"
    let expectedLine =
        $"Subject: =?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes expectedSubject)}?="
    Assert.Equal(expectedLine, subject)
    let ascii = Mime.buildMessage "test-boundary" testRecipient "Projeto X" "Corpo." []
    Assert.Equal("Subject: Leitura LexScholar: Projeto X", headerLines(ascii)[1])

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage caps the project name in the subject at 80 chars`` () =
    let message = Mime.buildMessage "test-boundary" testRecipient (String('a', 100)) "Corpo." []
    Assert.Equal(
        "Subject: Leitura LexScholar: " + String('a', 80),
        headerLines(message)[1])

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage subject cap never splits a surrogate pair`` () =
    let name = String('a', 79) + "👍" + "xxxx"
    let message = Mime.buildMessage "test-boundary" testRecipient name "Corpo." []
    let subject = headerLines(message)[1]
    Assert.Equal("Subject: Leitura LexScholar: " + String('a', 79), subject)

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage wraps base64 parts at 76 chars`` () =
    let longReading = String('x', 500)
    let sources = [ source docA "lei.pdf" "texto" ReadingSourceProvenance.SavedSummary ]
    let message = Mime.buildMessage "b" testRecipient "Projeto X" longReading sources
    for line in rawLines message do
        Assert.True(line.Length <= 76, $"line of {line.Length} chars: {line}")
    Assert.True((decodePart "b" 0 message).Contains(longReading))
    Assert.True((decodePart "b" 1 message).Contains(longReading))

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage handles empty reading nulls and no sources`` () =
    let message = Mime.buildMessage "test-boundary" testRecipient "" "" []
    Assert.Equal("Subject: Leitura LexScholar", headerLines(message)[1])
    Assert.True(containsIgnoreCase "inteligência artificial" (decodePart "test-boundary" 0 message))
    let nullish = Mime.buildMessage null (Unchecked.defaultof<RecipientEmail>) null null (Unchecked.defaultof<ReadingSource list>)
    Assert.True(nullish.Contains("multipart/alternative"), nullish)
    Assert.True(containsIgnoreCase "inteligência artificial" (decodePart "LexScholarBoundary" 0 nullish))

[<Fact; Trait("Task", "T001")>]
let ``Mime buildMessage folds long non-ASCII subjects into encoded-words of at most 75 chars`` () =
    let projectName =
        "Educação, Ação, Informação e Corações: Língua Portuguesa, Órgão e Lição Avançada"
    Assert.Equal(80, projectName.Length)
    let message = Mime.buildMessage "test-boundary" testRecipient projectName "Corpo." []
    let subjectHeader =
        let start = message.IndexOf("Subject: ", StringComparison.Ordinal) + "Subject: ".Length
        let endIndex = message.IndexOf("\r\nMIME-Version:", StringComparison.Ordinal)
        message.Substring(start, endIndex - start)
    let tokens =
        subjectHeader.Split([| ' '; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    Assert.True(tokens.Length > 1, subjectHeader)
    for token in tokens do
        Assert.True(token.Length <= 75, $"encoded-word of {token.Length} chars: {token}")
        Assert.StartsWith("=?UTF-8?B?", token)
        Assert.EndsWith("?=", token)
    let expectedSubject = $"Leitura LexScholar: {projectName}"
    let decodedBytes =
        tokens
        |> Array.map (fun token ->
            Convert.FromBase64String(token.Substring("=?UTF-8?B?".Length, token.Length - "=?UTF-8?B?".Length - "?=".Length)))
    // Every chunk alone must decode to valid UTF-8 (no split multi-byte sequence):
    // a split sequence would surface as U+FFFD in the per-chunk decode.
    let decodedPerChunk = decodedBytes |> Array.map Encoding.UTF8.GetString
    for decoded in decodedPerChunk do
        Assert.False(decoded.Contains('\uFFFD'), decoded)
    Assert.Equal(expectedSubject, String.concat "" decodedPerChunk)
    Assert.Equal(
        expectedSubject,
        Encoding.UTF8.GetString(Array.concat decodedBytes))

[<Fact; Trait("Task", "T001")>]
let ``ReadingPrompt buildMessages is PT-BR grounded with word guidance and numbered sources`` () =
    let sources =
        [ source docA "lei.pdf" "Texto integral da lei." ReadingSourceProvenance.SavedSummary
          source docB "edital.pdf" "Texto das páginas do edital." ReadingSourceProvenance.PageText ]
    let messages = ReadingPrompt.buildMessages sources
    Assert.Equal(2, messages.Length)
    Assert.Equal("system", fst messages.Head)
    Assert.Equal("user", fst (List.last messages))
    let system = snd messages.Head
    let user = snd (List.last messages)
    Assert.True(containsIgnoreCase "português brasileiro" system, system)
    Assert.True(system.Contains("1.500"), system)
    Assert.True(system.Contains("2.250"), system)
    Assert.True(containsIgnoreCase "minutos" system, system)
    Assert.True(containsIgnoreCase "somente" system, system)
    Assert.True(containsIgnoreCase "nunca invente" system, system)
    Assert.True(containsIgnoreCase "ausente" system, system)
    Assert.True(containsIgnoreCase "ambígua" system, system)
    Assert.True(containsIgnoreCase "conflitante" system, system)
    Assert.True(system.Contains("lei.pdf") || system.Contains("[nome"), system)
    Assert.True(containsIgnoreCase "cite" system, system)
    Assert.True(user.Contains("[1] (lei.pdf)"), user)
    Assert.True(user.Contains("Texto integral da lei."), user)
    Assert.True(user.Contains("[2] (edital.pdf)"), user)
    Assert.True(user.Contains("Texto das páginas do edital."), user)

[<Fact; Trait("Task", "T001")>]
let ``ReadingPrompt buildMessages handles empty and null source lists`` () =
    for sources in [ []; Unchecked.defaultof<ReadingSource list> ] do
        let messages = ReadingPrompt.buildMessages sources
        Assert.Equal(2, messages.Length)
        Assert.Equal("system", fst messages.Head)
        Assert.Equal("user", fst (List.last messages))
        Assert.False((snd (List.last messages)).Contains("[1] ("))
