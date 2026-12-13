/// Pure domain types and rules for project notes (F010): validated note input,
/// citation resolution with content URLs, and a zero-dependency safe block parser
/// that treats raw HTML/script syntax strictly as literal text (never HTML).
namespace LexScholar.Domain

open System

/// A citation as supplied by the researcher when creating or editing a note.
type CitationInput =
    { DocumentId: Guid
      PageNumber: int
      Label: string option }

/// A citation as stored on a note: the document's original file name is
/// snapshotted by the server at save time and preserved even if the document
/// is later removed from the project or deleted from the library.
type StoredNoteCitation =
    { DocumentId: Guid
      DocumentFileName: string
      PageNumber: int
      Label: string option }

/// Dynamically resolved availability of a cited document.
[<RequireQualifiedAccess>]
type CitationStatus =
    /// Document exists in the library and is associated with the project.
    | Available
    /// Document still exists in the library but is no longer associated with the project.
    | Unassociated
    /// Document no longer exists in the library.
    | DocumentDeleted

/// A stored citation resolved against current library/project state.
/// `ContentUrl` is `Some "/api/documents/{id:D}/content#page={n}"` when the
/// document is `Available` or `Unassociated`, and `None` when `DocumentDeleted`.
type ResolvedNoteCitation =
    { DocumentId: Guid
      DocumentFileName: string
      PageNumber: int
      Label: string option
      Status: CitationStatus
      ContentUrl: string option }

/// A researcher-authored local note belonging to exactly one project.
type ProjectNote =
    { Id: Guid
      ProjectId: Guid
      Title: string
      Body: string
      Citations: ResolvedNoteCitation list
      CreatedUtc: DateTimeOffset
      UpdatedUtc: DateTimeOffset }

/// Why note input (or a note mutation) was rejected. Membership, page-range,
/// and request-size checks are enforced at the application/server boundary and
/// also surface through this union so every layer shares one error vocabulary.
[<RequireQualifiedAccess>]
type NoteValidationError =
    | MissingTitle
    | TitleTooLong
    | BodyTooLong
    | TooManyCitations
    | DuplicateCitation
    | InvalidCitationDocument
    | InvalidCitationPage
    | CitationLabelTooLong
    | CitationDocumentNotInProject
    | CitationPageOutOfRange
    | InvalidRequest
    | RequestTooLarge

/// Note input after pure domain validation and normalization: the title is
/// trimmed, the body has `\n` line endings, and citation labels are trimmed
/// with blank labels normalized to `None`.
type ValidatedNoteInput =
    { Title: string
      Body: string
      Citations: CitationInput list }

/// One safe structured block of a rendered note. Blocks carry plain text only;
/// rendering them must never interpret the text as HTML.
[<RequireQualifiedAccess>]
type NoteBlock =
    | Heading of level: int * text: string
    | BulletList of items: string list
    | Quote of lines: string list
    | Paragraph of lines: string list

module Notebook =
    [<Literal>]
    let maximumTitleCharacters = 200

    [<Literal>]
    let maximumBodyCharacters = 100_000

    [<Literal>]
    let maximumCitations = 50

    [<Literal>]
    let maximumCitationLabelCharacters = 200

    /// HTTP request-body cap for note create/update payloads (256 KiB),
    /// enforced at the server boundary.
    [<Literal>]
    let maximumRequestBodyBytes = 262_144

    /// Normalizes `\r\n` and `\r` line endings to `\n`; `null` becomes `""`.
    let normalizeBody (body: string) : string =
        if isNull body then ""
        else body.Replace("\r\n", "\n").Replace("\r", "\n")

    let private containsNul (value: string) : bool =
        not (isNull value) && value.Contains('\u0000')

    /// Title: required, trimmed length `1..200`, no NUL. Returns the trimmed title.
    let validateTitle (title: string) : Result<string, NoteValidationError> =
        if containsNul title then
            Error NoteValidationError.InvalidRequest
        elif isNull title then
            Error NoteValidationError.MissingTitle
        else
            let trimmed = title.Trim()
            if trimmed.Length = 0 then Error NoteValidationError.MissingTitle
            elif trimmed.Length > maximumTitleCharacters then Error NoteValidationError.TitleTooLong
            else Ok trimmed

    /// Body: optional, line endings normalized to `\n`, length `0..100_000`
    /// after normalization, no NUL. Returns the normalized body.
    let validateBody (body: string) : Result<string, NoteValidationError> =
        if containsNul body then
            Error NoteValidationError.InvalidRequest
        else
            let normalized = normalizeBody body
            if normalized.Length > maximumBodyCharacters then Error NoteValidationError.BodyTooLong
            else Ok normalized

    let private validateCitation (citation: CitationInput) : Result<CitationInput, NoteValidationError> =
        if citation.DocumentId = Guid.Empty then
            Error NoteValidationError.InvalidCitationDocument
        elif citation.PageNumber < 1 then
            Error NoteValidationError.InvalidCitationPage
        else
            match citation.Label with
            | None -> Ok citation
            | Some label when containsNul label ->
                Error NoteValidationError.InvalidRequest
            | Some label when isNull label ->
                Ok { citation with Label = None }
            | Some label ->
                let trimmed = label.Trim()
                if trimmed.Length = 0 then Ok { citation with Label = None }
                elif trimmed.Length > maximumCitationLabelCharacters then
                    Error NoteValidationError.CitationLabelTooLong
                else
                    Ok { citation with Label = Some trimmed }

    /// Citations: `0..50` items, each with a non-empty `DocumentId`,
    /// `PageNumber >= 1`, and an optional trimmed label of at most 200 chars
    /// (blank normalized to `None`, no NUL), unique by `(DocumentId, PageNumber)`
    /// within the note. Per-citation rules are checked in list order before
    /// the duplicate-pair rule.
    let validateCitations (citations: CitationInput list) : Result<CitationInput list, NoteValidationError> =
        if citations.Length > maximumCitations then
            Error NoteValidationError.TooManyCitations
        else
            let rec validateAll remaining validatedRev =
                match remaining with
                | [] -> Ok (List.rev validatedRev)
                | citation :: rest ->
                    match validateCitation citation with
                    | Error err -> Error err
                    | Ok valid -> validateAll rest (valid :: validatedRev)

            match validateAll citations [] with
            | Error err -> Error err
            | Ok validated ->
                let keys = validated |> List.map (fun c -> c.DocumentId, c.PageNumber)
                if (keys |> List.distinct).Length <> keys.Length then
                    Error NoteValidationError.DuplicateCitation
                else
                    Ok validated

    /// Pure input validation for creating or editing a note, in precedence
    /// order: title, then body, then citations (count, per-citation rules,
    /// duplicate `(DocumentId, PageNumber)` pairs).
    let validateInput (title: string) (body: string) (citations: CitationInput list) :
        Result<ValidatedNoteInput, NoteValidationError> =
        match validateTitle title with
        | Error err -> Error err
        | Ok title ->
            match validateBody body with
            | Error err -> Error err
            | Ok body ->
                match validateCitations citations with
                | Error err -> Error err
                | Ok citations ->
                    Ok { Title = title; Body = body; Citations = citations }

    /// The PDF content URL for a citation, present unless the document was
    /// deleted from the library.
    let contentUrl (status: CitationStatus) (documentId: Guid) (pageNumber: int) : string option =
        match status with
        | CitationStatus.DocumentDeleted -> None
        | CitationStatus.Available
        | CitationStatus.Unassociated ->
            Some $"/api/documents/{documentId:D}/content#page={pageNumber}"

    /// Resolves a stored citation against its current availability status,
    /// preserving the snapshotted file name, page, and label.
    let resolve (stored: StoredNoteCitation) (status: CitationStatus) : ResolvedNoteCitation =
        { DocumentId = stored.DocumentId
          DocumentFileName = stored.DocumentFileName
          PageNumber = stored.PageNumber
          Label = stored.Label
          Status = status
          ContentUrl = contentUrl status stored.DocumentId stored.PageNumber }

    type private LineKind =
        | Blank
        | HeadingLine of level: int * text: string
        | BulletLine of text: string
        | QuoteLine of text: string
        | TextLine of text: string

    let private classify (line: string) : LineKind =
        let trimmed = line.Trim()
        if trimmed.Length = 0 then
            Blank
        else
            let heading =
                [ 3; 2; 1 ]
                |> List.tryPick (fun level ->
                    let marker = String('#', level)
                    if trimmed = marker then Some(level, "")
                    elif trimmed.StartsWith(marker + " ") then Some(level, trimmed.Substring(level).Trim())
                    else None)

            match heading with
            | Some(level, text) -> HeadingLine(level, text)
            | None ->
                if trimmed = "-" || trimmed = "*" then BulletLine ""
                elif trimmed.StartsWith("- ") || trimmed.StartsWith("* ") then BulletLine(trimmed.Substring(1).Trim())
                elif trimmed = ">" then QuoteLine ""
                elif trimmed.StartsWith(">") then QuoteLine(trimmed.Substring(1).Trim())
                else TextLine trimmed

    type private Accumulator =
        | ParagraphAcc of revLines: string list
        | BulletAcc of revItems: string list
        | QuoteAcc of revLines: string list

    let private blockOf (accumulator: Accumulator) : NoteBlock =
        match accumulator with
        | ParagraphAcc revLines -> NoteBlock.Paragraph(List.rev revLines)
        | BulletAcc revItems -> NoteBlock.BulletList(List.rev revItems)
        | QuoteAcc revLines -> NoteBlock.Quote(List.rev revLines)

    /// Parses a note body into safe structured blocks. Line endings are
    /// normalized first; blank lines separate blocks. `#`/`##`/`###` lines
    /// (followed by a space or end of line) become headings of level 1–3,
    /// consecutive `-`/`*` lines form one bullet list, consecutive `>` lines
    /// form one quote, and all other consecutive lines form a paragraph.
    /// Everything else — including raw HTML, `<script>` tags, and event-handler
    /// syntax — is preserved literally as plain text.
    let parseBlocks (body: string) : NoteBlock list =
        let lines = (normalizeBody body).Split('\n')

        let flush (blocksRev, current) =
            match current with
            | None -> blocksRev, None
            | Some accumulator -> blockOf accumulator :: blocksRev, None

        let (blocksRev, current) =
            lines
            |> Array.fold
                (fun (blocksRev, current) line ->
                    match classify line with
                    | Blank -> flush (blocksRev, current)
                    | HeadingLine(level, text) ->
                        let blocksRev, _ = flush (blocksRev, current)
                        NoteBlock.Heading(level, text) :: blocksRev, None
                    | BulletLine text ->
                        match current with
                        | Some(BulletAcc revItems) -> blocksRev, Some(BulletAcc(text :: revItems))
                        | _ ->
                            let blocksRev, _ = flush (blocksRev, current)
                            blocksRev, Some(BulletAcc [ text ])
                    | QuoteLine text ->
                        match current with
                        | Some(QuoteAcc revLines) -> blocksRev, Some(QuoteAcc(text :: revLines))
                        | _ ->
                            let blocksRev, _ = flush (blocksRev, current)
                            blocksRev, Some(QuoteAcc [ text ])
                    | TextLine text ->
                        match current with
                        | Some(ParagraphAcc revLines) -> blocksRev, Some(ParagraphAcc(text :: revLines))
                        | _ ->
                            let blocksRev, _ = flush (blocksRev, current)
                            blocksRev, Some(ParagraphAcc [ text ]))
                ([], None)

        let blocksRev, _ = flush (blocksRev, current)
        List.rev blocksRev
