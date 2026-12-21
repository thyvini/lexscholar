/// Page text of a stored original for summaries (F003, research.md section 3)
/// and local retrieval indexing / >100-page subset summarization (F008).
module LexScholar.Infrastructure.PdfText

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open UglyToad.PdfPig
open UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor
open LexScholar.Application
open LexScholar.Domain

/// Longest document that is summarized in a single whole-document pass (matches ImportLimits.MaxPages).
let maximumPages = 2_000

/// Control characters removed, whitespace runs collapsed to one space.
let private normalise (text: string) =
    let builder = StringBuilder(text.Length)
    let mutable pendingSpace = false
    for character in text do
        if Char.IsWhiteSpace character then pendingSpace <- true
        elif not (Char.IsControl character) then
            if pendingSpace && builder.Length > 0 then builder.Append(' ') |> ignore
            pendingSpace <- false
            builder.Append(character) |> ignore
    builder.ToString()

let private read (stream: IO.Stream) (cancellationToken: CancellationToken) : Result<PageText list, Summarize.ExtractionError> =
    use document = PdfDocument.Open(stream)
    if document.NumberOfPages > maximumPages then
        Error Summarize.ExtractionError.TooManyPages
    else
        [ for number in 1 .. document.NumberOfPages do
            cancellationToken.ThrowIfCancellationRequested()
            // The number is the page's position, never read from its text.
            { Number = number; Text = normalise (ContentOrderTextExtractor.GetText(document.GetPage(number))) } ]
        |> Ok

let private readAll (stream: IO.Stream) (cancellationToken: CancellationToken) : Result<PageText list, IndexExtractionError> =
    use document = PdfDocument.Open(stream)
    [ for number in 1 .. document.NumberOfPages do
        cancellationToken.ThrowIfCancellationRequested()
        { Number = number; Text = normalise (ContentOrderTextExtractor.GetText(document.GetPage(number))) } ]
    |> Ok

let private readSelected (stream: IO.Stream) (selectedPages: int list) (cancellationToken: CancellationToken) : Result<PageText list, Summarize.ExtractionError> =
    use document = PdfDocument.Open(stream)
    match PageSelection.validate document.NumberOfPages selectedPages with
    | Error _ -> Error Summarize.ExtractionError.DocumentUnavailable
    | Ok validPages ->
        [ for number in validPages do
            cancellationToken.ThrowIfCancellationRequested()
            // Preserve true 1-based physical page position, never renumbering.
            { Number = number; Text = normalise (ContentOrderTextExtractor.GetText(document.GetPage(number))) } ]
        |> Ok

let extractPagesWith (beforeRead: IO.Stream -> Task) (dataDirectory: string) (documentId: Guid) (cancellationToken: CancellationToken)
    : Task<Result<PageText list, Summarize.ExtractionError>> = task {
    match! VerifiedDocumentContent.openRead dataDirectory documentId cancellationToken with
    | Error DocumentNotFound -> return Error Summarize.ExtractionError.DocumentNotFound
    | Error DocumentUnavailable -> return Error Summarize.ExtractionError.DocumentUnavailable
    | Ok content ->
        use stream = content.Stream
        try
            do! beforeRead stream
            return! Task.Run((fun () -> read stream cancellationToken), cancellationToken)
        with ex when not (ex :? OperationCanceledException) ->
            return Error Summarize.ExtractionError.DocumentUnavailable }

let extractPages dataDirectory documentId cancellationToken =
    extractPagesWith (fun _ -> Task.CompletedTask) dataDirectory documentId cancellationToken

/// Extracts every physical page of an already-imported document for local FTS5 indexing,
/// without the 100-page summary cap.
let extractAllPagesWith (beforeRead: IO.Stream -> Task) (dataDirectory: string) (documentId: Guid) (cancellationToken: CancellationToken)
    : Task<Result<PageText list, IndexExtractionError>> = task {
    match! VerifiedDocumentContent.openRead dataDirectory documentId cancellationToken with
    | Error DocumentNotFound
    | Error DocumentUnavailable -> return Error IndexExtractionError.DocumentUnavailable
    | Ok content ->
        use stream = content.Stream
        try
            do! beforeRead stream
            return! Task.Run((fun () -> readAll stream cancellationToken), cancellationToken)
        with ex when not (ex :? OperationCanceledException) ->
            return Error IndexExtractionError.ExtractionFailed }

let extractAllPages dataDirectory documentId cancellationToken =
    extractAllPagesWith (fun _ -> Task.CompletedTask) dataDirectory documentId cancellationToken

/// Extracts only validated physical pages (1..100 unique pages) from any imported document,
/// preserving true physical page numbers for citation verification.
let extractSelectedPagesWith (beforeRead: IO.Stream -> Task) (dataDirectory: string) (documentId: Guid) (selectedPages: int list) (cancellationToken: CancellationToken)
    : Task<Result<PageText list, Summarize.ExtractionError>> = task {
    match! VerifiedDocumentContent.openRead dataDirectory documentId cancellationToken with
    | Error DocumentNotFound -> return Error Summarize.ExtractionError.DocumentNotFound
    | Error DocumentUnavailable -> return Error Summarize.ExtractionError.DocumentUnavailable
    | Ok content ->
        use stream = content.Stream
        try
            do! beforeRead stream
            return! Task.Run((fun () -> readSelected stream selectedPages cancellationToken), cancellationToken)
        with ex when not (ex :? OperationCanceledException) ->
            return Error Summarize.ExtractionError.DocumentUnavailable }

let extractSelectedPages dataDirectory documentId selectedPages cancellationToken =
    extractSelectedPagesWith (fun _ -> Task.CompletedTask) dataDirectory documentId selectedPages cancellationToken
