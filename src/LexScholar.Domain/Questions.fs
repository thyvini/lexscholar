/// Pure domain types and rules for grounded questions and answers (F011):
/// validated question text, searchable-term extraction for retrieval,
/// bounded evidence selection, strict citation verification of model
/// responses, and the stored/resolved Q&A entry shapes. No I/O; the prompt
/// builder returns plain role/content strings so this layer has zero
/// dependency on Application.
namespace LexScholar.Domain

open System
open System.Collections.Generic
open System.Globalization
open System.Text
open System.Text.Json

/// Why a question was rejected locally.
[<RequireQualifiedAccess>]
type QuestionValidationError =
    | BlankQuestion
    | QuestionTooLong
    | InvalidQuestionCharacter

/// A validated researcher question: trimmed, `\n` line endings, `1..1000` chars.
type QuestionText = { Value: string }

module QuestionText =
    [<Literal>]
    let maximumLength = 1_000

    let create (raw: string) : Result<QuestionText, QuestionValidationError> =
        if isNull raw then Error QuestionValidationError.BlankQuestion
        elif raw.Contains('\u0000') then Error QuestionValidationError.InvalidQuestionCharacter
        else
            let normalized = raw.Replace("\r\n", "\n").Replace("\r", "\n").Trim()
            if normalized.Length = 0 then Error QuestionValidationError.BlankQuestion
            elif normalized.Length > maximumLength then Error QuestionValidationError.QuestionTooLong
            else Ok { Value = normalized }

module QuestionQuery =
    [<Literal>]
    let maximumTerms = 8

    [<Literal>]
    let minimumTermLength = 2

    [<Literal>]
    let maximumTermLength = 100

    let private fold (value: string) : string =
        let decomposed = value.Normalize(NormalizationForm.FormD)
        let builder = StringBuilder()
        for c in decomposed do
            if CharUnicodeInfo.GetUnicodeCategory(c) <> UnicodeCategory.NonSpacingMark then
                builder.Append(c) |> ignore
        builder.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant()

    let private stopWords: HashSet<string> =
        HashSet
            [| "o"; "a"; "os"; "as"; "um"; "uma"; "uns"; "umas"; "de"; "da"; "do"; "das"; "dos"
               "em"; "no"; "na"; "nos"; "nas"; "para"; "por"; "com"; "sem"; "sob"; "sobre"; "entre"
               "ate"; "que"; "qual"; "quais"; "quem"; "como"; "onde"; "quando"; "porque"; "por que"
               "pois"; "se"; "ou"; "mas"; "nem"; "ja"; "nao"; "sim"; "ser"; "sao"; "foi"; "foram"
               "era"; "esta"; "estao"; "ter"; "tem"; "ha"; "ao"; "aos"; "pelo"; "pela"; "pelos"
               "pelas"; "este"; "estes"; "estas"; "esse"; "essa"; "esses"; "essas"; "isso"; "isto"
               "aquilo"; "the"; "is"; "are"; "was"; "were"; "what"; "which"; "who"; "how"; "where"
               "when"; "why"; "in"; "on"; "at"; "of"; "to"; "for"; "with"; "from"; "by"; "about"
               "and"; "or"; "not"; "an"; "be"; "do"; "does"; "did"; "can"; "could"; "should"; "would" |]

    let private isTokenChar (c: char) =
        Char.IsLetterOrDigit c
        || CharUnicodeInfo.GetUnicodeCategory c = UnicodeCategory.NonSpacingMark

    let private isInternalPunctuation (c: char) = c = '.' || c = '-' || c = '/'

    /// Raw tokens: letter/digit runs, keeping `.`/`-`/`/` only when internal
    /// (directly between alphanumeric characters), so `14.133/2021` and
    /// `arquivo.pdf` stay intact while outer punctuation such as `prazo?`
    /// or `art.` is stripped, and other punctuation separates tokens.
    let private rawTokens (text: string) : string list =
        let tokens = ResizeArray<string>()
        let mutable i = 0
        while i < text.Length do
            if isTokenChar text[i] then
                let builder = StringBuilder()
                let mutable continues = true
                while continues && i < text.Length do
                    let c = text[i]
                    if isTokenChar c then
                        builder.Append(c) |> ignore
                        i <- i + 1
                    elif
                        isInternalPunctuation c
                        && builder.Length > 0
                        && i + 1 < text.Length
                        && Char.IsLetterOrDigit text[i + 1]
                    then
                        builder.Append(c) |> ignore
                        i <- i + 1
                    else
                        continues <- false
                let token = builder.ToString()
                if token.Length > 0 then tokens.Add(token)
            else
                i <- i + 1
        Seq.toList tokens

    /// Searchable terms for `Retrieval.Store.Search`: stop words removed
    /// (case- and diacritic-insensitively), lengths bounded to `2..100`,
    /// deduplicated case-insensitively in first-seen order, capped at 8.
    /// Returns `[]` (never throws) when nothing searchable remains.
    let extractTerms (question: string) : string list =
        if isNull question then []
        else
            let seen = HashSet<string>()
            let mutable termsRev: string list = []
            for token in rawTokens question do
                if termsRev.Length < maximumTerms then
                    let folded = fold token
                    let key = token.ToLowerInvariant()
                    if
                        token.Length >= minimumTermLength
                        && token.Length <= maximumTermLength
                        && not (stopWords.Contains folded)
                        && seen.Add(key)
                    then
                        termsRev <- token :: termsRev
            List.rev termsRev

/// One candidate evidence passage supplied to the model.
type EvidencePassage =
    { DocumentId: Guid
      OriginalFileName: string
      PageNumber: int
      Text: string }

/// Compact preview of a selected passage (no text) for confirmation UIs.
type EvidencePreviewItem =
    { DocumentId: Guid
      FileName: string
      PageNumber: int }

module EvidenceSelection =
    [<Literal>]
    let maximumPassages = 12

    [<Literal>]
    let maximumTotalCharacters = 24_000

    [<Literal>]
    let maximumPassageCharacters = 2_500

    let private truncate (text: string) : string =
        let trimmed = text.Trim()
        if trimmed.Length <= maximumPassageCharacters then trimmed
        else trimmed.Substring(0, maximumPassageCharacters - 1) + "…"

    /// Valid passages only (non-empty document, page `>= 1`, non-blank text),
    /// deduplicated by `(DocumentId, PageNumber)` in candidate rank order,
    /// trimmed/truncated per passage, then taken in order up to
    /// `maximumPassages` while the total stays within
    /// `maximumTotalCharacters` (at least one passage when any is valid).
    let selectPassages (candidates: EvidencePassage list) : EvidencePassage list =
        if isNull (box candidates) then []
        else
            let seen = HashSet<Guid * int>()
            let valid =
                candidates
                |> List.filter (fun p ->
                    p.DocumentId <> Guid.Empty
                    && p.PageNumber >= 1
                    && not (String.IsNullOrWhiteSpace p.Text)
                    && seen.Add(p.DocumentId, p.PageNumber))
                |> List.map (fun p -> { p with Text = truncate p.Text })

            let rec take remaining totalLength selectedRev =
                match remaining with
                | [] -> List.rev selectedRev
                | p :: rest ->
                    let count = selectedRev.Length
                    let nextTotal = totalLength + p.Text.Length
                    if count >= maximumPassages then List.rev selectedRev
                    elif count = 0 || nextTotal <= maximumTotalCharacters then
                        take rest nextTotal (p :: selectedRev)
                    else
                        List.rev selectedRev

            take valid 0 []

    let previewOf (passages: EvidencePassage list) : EvidencePreviewItem list =
        if isNull (box passages) then []
        else
            passages
            |> List.map (fun p ->
                { DocumentId = p.DocumentId
                  FileName = p.OriginalFileName
                  PageNumber = p.PageNumber })

/// A citation as stored on a Q&A entry, copied from a supplied passage.
type StoredAnswerCitation =
    { DocumentId: Guid
      OriginalFileName: string
      PageNumber: int }

/// A stored citation resolved against current document state.
type ResolvedAnswerCitation =
    { DocumentId: Guid
      OriginalFileName: string
      PageNumber: int
      Status: CitationStatus
      ContentUrl: string option }

/// One answer point as stored, with its verified citations.
type StoredAnswerPoint =
    { Text: string
      Citations: StoredAnswerCitation list }

/// One answer point resolved for display.
type ResolvedAnswerPoint =
    { Text: string
      Citations: ResolvedAnswerCitation list }

/// Scope index coverage captured when a question was answered.
type QaCoverageSnapshot =
    { TotalDocuments: int
      IndexedDocuments: int
      PendingDocuments: int
      FailedDocuments: int
      UnreadablePages: int }

/// Provenance of the service that produced an answer.
type QaProvenance =
    { ProviderLabel: string
      ServiceHost: string
      Model: string
      InspectedPassageCount: int
      InspectedDocumentCount: int }

/// A stored grounded Q&A entry.
type StoredQaEntry =
    { Id: Guid
      Scope: RetrievalScope
      ScopeDocumentFileName: string option
      Question: string
      InsufficientEvidence: bool
      Points: StoredAnswerPoint list
      DroppedCitationsCount: int
      Coverage: QaCoverageSnapshot
      Provenance: QaProvenance
      CreatedUtc: DateTimeOffset }

/// A stored Q&A entry with citations resolved against current state.
type ResolvedQaEntry =
    { Id: Guid
      Scope: RetrievalScope
      ScopeDocumentFileName: string option
      Question: string
      InsufficientEvidence: bool
      Points: ResolvedAnswerPoint list
      DroppedCitationsCount: int
      Coverage: QaCoverageSnapshot
      Provenance: QaProvenance
      CreatedUtc: DateTimeOffset }

module QaCitation =
    /// `/api/documents/{id:D}/content#page={n}` unless the document was
    /// deleted — exactly `Notebook.contentUrl`, reordered for Q&A callers.
    let contentUrl (documentId: Guid) (pageNumber: int) (status: CitationStatus) : string option =
        Notebook.contentUrl status documentId pageNumber

module QaPrompt =
    /// `(role, content)` pairs: a strict Brazilian-Portuguese system
    /// instruction demanding JSON-only grounded answers, then the question
    /// with passages numbered `[1] (file, p. N)` followed by their text.
    let buildMessages (question: QuestionText) (passages: EvidencePassage list) : (string * string) list =
        let system =
            String.concat
                "\n"
                [ "Você é um assistente de pesquisa. Responda SOMENTE em português brasileiro (Brasil), qualquer que seja o idioma dos trechos fornecidos."
                  "Baseie-se ESTRITAMENTE nos trechos numerados [1]..[N] fornecidos nesta mensagem; nunca invente fatos, documentos ou números de página."
                  "Cite apenas os números dos trechos que sustentam cada ponto."
                  "Se a evidência estiver ausente, ambígua ou conflitante, defina \"insufficientEvidence\": true e deixe isso claro na resposta."
                  "Responda SOMENTE com JSON válido, sem texto adicional, exatamente neste formato: {\"insufficientEvidence\": boolean, \"points\": [{\"text\": \"...\", \"passages\": [1, 2]}]}." ]

        let questionText = if isNull (box question) then "" else question.Value
        let passageBlock =
            match passages with
            | [] -> ""
            | _ ->
                passages
                |> List.mapi (fun index p -> $"[{index + 1}] ({p.OriginalFileName}, p. {p.PageNumber})\n{p.Text}")
                |> String.concat "\n\n"

        let user =
            if String.IsNullOrEmpty passageBlock then $"Pergunta:\n{questionText}"
            else $"Pergunta:\n{questionText}\n\nTrechos:\n{passageBlock}"

        [ "system", system; "user", user ]

/// Why a model response could not be turned into a verified answer.
[<RequireQualifiedAccess>]
type QaResponseParseError =
    | EmptyResponse
    | InvalidJson
    | MissingFields
    | NoPointsWhenSufficient

/// A model answer whose every citation was verified against the supplied
/// passages; `DroppedCitationsCount` records references that were dropped.
type ParsedQaAnswer =
    { InsufficientEvidence: bool
      Points: StoredAnswerPoint list
      DroppedCitationsCount: int }

module QaResponseParser =
    let private stripFences (raw: string) : string =
        let trimmed = raw.Trim()
        if not (trimmed.StartsWith("```")) then trimmed
        elif not (trimmed.Contains('\n')) then
            let rest = trimmed.Substring(3).Trim()
            let rest =
                if rest.StartsWith("json", StringComparison.OrdinalIgnoreCase) then
                    rest.Substring(4).Trim()
                else
                    rest
            if rest.EndsWith("```") then rest.Substring(0, rest.Length - 3).Trim()
            else rest
        else
            let lines = trimmed.Split('\n')
            let first = lines[0].Trim()
            let remainder = first.Substring(3).Trim()
            let firstContent =
                if remainder.StartsWith("json", StringComparison.OrdinalIgnoreCase) then
                    remainder.Substring(4).Trim()
                else
                    remainder
            let bodyLines =
                if lines.Length > 1 then lines[1..] else [||]
            let bodyLines =
                if bodyLines.Length > 0 && (bodyLines[bodyLines.Length - 1]).Trim().StartsWith("```") then
                    bodyLines[.. bodyLines.Length - 2]
                else
                    bodyLines
            let body = String.concat "\n" bodyLines
            if String.IsNullOrWhiteSpace firstContent then body.Trim()
            elif String.IsNullOrWhiteSpace body then firstContent
            else firstContent + "\n" + body.Trim()

    /// Verifies a model response against `suppliedPassages`: 1-based passage
    /// references map to the supplied passage's stored citation (deduplicated
    /// per point); out-of-range or non-integer references are dropped and
    /// counted — never fabricated. A sufficient answer needs at least one
    /// non-blank point; an insufficient-evidence answer may have none.
    let parse (suppliedPassages: EvidencePassage list) (rawOutput: string) : Result<ParsedQaAnswer, QaResponseParseError> =
        if String.IsNullOrWhiteSpace rawOutput then Error QaResponseParseError.EmptyResponse
        else
            let cleaned = stripFences rawOutput
            if String.IsNullOrWhiteSpace cleaned then Error QaResponseParseError.EmptyResponse
            else
                let supplied = if isNull (box suppliedPassages) then [] else suppliedPassages
                try
                    use document = JsonDocument.Parse(cleaned)
                    let root = document.RootElement
                    let insufficient =
                        match root.ValueKind with
                        | JsonValueKind.Object ->
                            match root.TryGetProperty("insufficientEvidence") with
                            | true, el when el.ValueKind = JsonValueKind.True -> Some true
                            | true, el when el.ValueKind = JsonValueKind.False -> Some false
                            | _ -> None
                        | _ -> None

                    let pointsElement =
                        match root.ValueKind with
                        | JsonValueKind.Object ->
                            match root.TryGetProperty("points") with
                            | true, el when el.ValueKind = JsonValueKind.Array -> Some el
                            | _ -> None
                        | _ -> None

                    match insufficient, pointsElement with
                    | Some insufficientEvidence, Some pointsEl ->
                        let mutable dropped = 0
                        let mutable pointsRev: StoredAnswerPoint list = []
                        for pointEl in pointsEl.EnumerateArray() do
                            let text =
                                if pointEl.ValueKind = JsonValueKind.Object then
                                    match pointEl.TryGetProperty("text") with
                                    | true, el when el.ValueKind = JsonValueKind.String -> el.GetString()
                                    | _ -> null
                                else
                                    null
                            let trimmedText = if isNull text then "" else text.Trim()
                            if trimmedText.Length > 0 then
                                let seen = HashSet<int>()
                                let mutable citationsRev: StoredAnswerCitation list = []
                                match pointEl.TryGetProperty("passages") with
                                | true, passagesEl when passagesEl.ValueKind = JsonValueKind.Array ->
                                    for passageEl in passagesEl.EnumerateArray() do
                                        match
                                            if passageEl.ValueKind = JsonValueKind.Number then
                                                passageEl.TryGetInt32()
                                            else
                                                false, 0
                                        with
                                        | true, k when k >= 1 && k <= supplied.Length ->
                                            if seen.Add(k) then
                                                let p = supplied[k - 1]
                                                citationsRev <-
                                                    { DocumentId = p.DocumentId
                                                      OriginalFileName = p.OriginalFileName
                                                      PageNumber = p.PageNumber }
                                                    :: citationsRev
                                        | _ -> dropped <- dropped + 1
                                | _ -> ()
                                pointsRev <-
                                    { Text = trimmedText; Citations = List.rev citationsRev } :: pointsRev
                        let points = List.rev pointsRev
                        if not insufficientEvidence && points.IsEmpty then
                            Error QaResponseParseError.NoPointsWhenSufficient
                        else
                            Ok
                                { InsufficientEvidence = insufficientEvidence
                                  Points = points
                                  DroppedCitationsCount = dropped }
                    | _ -> Error QaResponseParseError.MissingFields
                with :? JsonException ->
                    Error QaResponseParseError.InvalidJson
