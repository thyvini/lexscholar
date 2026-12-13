/// Pure types and rules for local PDF retrieval and bounded large-PDF page selection (F008).
namespace LexScholar.Domain

open System
open System.Collections.Generic
open System.Globalization
open System.Text

/// Search scope for local full-text retrieval.
[<RequireQualifiedAccess>]
type RetrievalScope =
    | Library
    | Project of projectId: Guid
    | Document of documentId: Guid

/// One parsed search clause ready for safe SQLite FTS5 query construction.
[<RequireQualifiedAccess>]
type QueryClause =
    | Term of text: string
    | Prefix of text: string
    | Phrase of terms: string list

/// Validated search query with safe FTS5 MATCH expression.
type ParsedQuery =
    { Raw: string
      Clauses: QueryClause list
      FtsExpression: string }

/// Why a search query was rejected locally.
[<RequireQualifiedAccess>]
type QueryError =
    | EmptyQuery
    | QueryTooLong of maximumCharacters: int
    | NoSearchableTerms
    | TooManyClauses of maximumClauses: int

/// One plain-text or matched segment of a search excerpt (never raw HTML).
type SnippetSegment =
    { Text: string
      IsMatch: bool }

/// One ranked matching page returned by local retrieval.
type RetrievedPassage =
    { DocumentId: Guid
      OriginalFileName: string
      PageCount: int
      PageNumber: int
      Score: float
      Snippet: SnippetSegment list }

/// Local indexing status for a single library document.
[<RequireQualifiedAccess>]
type IndexStatus =
    | Pending
    | Indexed
    | Failed of errorCode: string

/// Indexing status and unreadable-page detail for one library document.
type DocumentIndexInfo =
    { DocumentId: Guid
      Status: IndexStatus
      TotalPages: int
      IndexedPages: int
      ReadablePages: int
      UnreadablePages: int
      UnreadablePageNumbers: int list
      UpdatedUtc: DateTimeOffset option }

/// Aggregate index coverage and readability counts for a scope.
type ScopeIndexCoverage =
    { TotalDocuments: int
      IndexedDocuments: int
      PendingDocuments: int
      FailedDocuments: int
      UnreadablePages: int
      DocumentsWithUnreadablePages: int
      FullyUnreadableDocuments: int }

/// One paginated search response together with scope index coverage.
type RetrievalPage =
    { Hits: RetrievedPassage list
      TotalHits: int
      Limit: int
      Offset: int
      Coverage: ScopeIndexCoverage }

/// Stored normalized page text for grounded retrieval reuse (F011 seam).
type IndexedPageContent =
    { DocumentId: Guid
      OriginalFileName: string
      PageNumber: int
      Text: string }

/// Why a large-PDF page selection was rejected locally.
[<RequireQualifiedAccess>]
type PageSelectionError =
    | EmptySelection
    | TooManySelectedPages of maximumPages: int
    | PageOutOfRange of page: int * totalPages: int
    | InvalidSyntax

module RetrievalQuery =
    [<Literal>]
    let maximumCharacters = 500

    [<Literal>]
    let maximumClauses = 20

    [<Literal>]
    let minimumPrefixLength = 2

    let private isTokenChar (c: char) =
        Char.IsLetterOrDigit c
        || CharUnicodeInfo.GetUnicodeCategory c = UnicodeCategory.NonSpacingMark

    let private letterOrDigitCount (token: string) =
        let mutable count = 0
        for c in token do
            if Char.IsLetterOrDigit c then
                count <- count + 1
        count

    let private extractTokens (text: string) : string list =
        let tokens = ResizeArray<string>()
        let mutable i = 0
        while i < text.Length do
            if isTokenChar text[i] then
                let start = i
                while i < text.Length && isTokenChar text[i] do
                    i <- i + 1
                let token = text.Substring(start, i - start)
                if letterOrDigitCount token > 0 then
                    tokens.Add token
            else
                i <- i + 1
        Seq.toList tokens

    let private escapeFtsString (value: string) = value.Replace("\"", "\"\"")

    let private renderClause =
        function
        | QueryClause.Term text -> $"\"{escapeFtsString text}\""
        | QueryClause.Prefix text -> $"\"{escapeFtsString text}\"*"
        | QueryClause.Phrase terms ->
            let joined = String.concat " " terms
            $"\"{escapeFtsString joined}\""

    let parse (raw: string) : Result<ParsedQuery, QueryError> =
        let safeRaw = if isNull raw then "" else raw
        let trimmed = safeRaw.Trim()
        if String.IsNullOrEmpty trimmed then
            Error QueryError.EmptyQuery
        elif trimmed.Length > maximumCharacters then
            Error (QueryError.QueryTooLong maximumCharacters)
        else
            let normalized = trimmed.Normalize(NormalizationForm.FormC)
            let clauses = ResizeArray<QueryClause>()
            let mutable i = 0
            while i < normalized.Length do
                if normalized[i] = '"' then
                    let closing = normalized.IndexOf('"', i + 1)
                    if closing > i then
                        let inner = normalized.Substring(i + 1, closing - i - 1)
                        match extractTokens inner with
                        | [] -> ()
                        | phraseTerms -> clauses.Add(QueryClause.Phrase phraseTerms)
                        i <- closing + 1
                    else
                        // Unmatched quote: ignore the quote character and parse remaining terms safely.
                        i <- i + 1
                elif isTokenChar normalized[i] then
                    let start = i
                    while i < normalized.Length && isTokenChar normalized[i] do
                        i <- i + 1
                    let token = normalized.Substring(start, i - start)
                    let alnumCount = letterOrDigitCount token
                    let hasWildcard = i < normalized.Length && normalized[i] = '*'
                    if hasWildcard then
                        i <- i + 1
                    if alnumCount > 0 then
                        if hasWildcard && alnumCount >= minimumPrefixLength then
                            clauses.Add(QueryClause.Prefix token)
                        else
                            clauses.Add(QueryClause.Term token)
                else
                    i <- i + 1

            if clauses.Count = 0 then
                Error QueryError.NoSearchableTerms
            elif clauses.Count > maximumClauses then
                Error (QueryError.TooManyClauses maximumClauses)
            else
                let clauseList = Seq.toList clauses
                let ftsExpression = clauseList |> List.map renderClause |> String.concat " "
                Ok
                    { Raw = trimmed
                      Clauses = clauseList
                      FtsExpression = ftsExpression }

module PageSelection =
    [<Literal>]
    let maximumPages = 100

    let validate (totalPages: int) (pages: int list) : Result<int list, PageSelectionError> =
        if pages.IsEmpty then
            Error PageSelectionError.EmptySelection
        else
            match pages |> List.tryFind (fun p -> p < 1 || p > totalPages) with
            | Some bad -> Error (PageSelectionError.PageOutOfRange(bad, totalPages))
            | None ->
                let unique = pages |> List.distinct |> List.sort
                if unique.Length > maximumPages then
                    Error (PageSelectionError.TooManySelectedPages maximumPages)
                else
                    Ok unique

    let private tryParseNonNegativeInt (text: string) =
        if String.IsNullOrEmpty text || not (text |> Seq.forall Char.IsAsciiDigit) then
            None
        else
            match Int32.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, value -> Some value
            | false, _ -> None

    let parseRangeExpression (totalPages: int) (input: string) : Result<int list, PageSelectionError> =
        let trimmed = if isNull input then "" else input.Trim()
        if String.IsNullOrEmpty trimmed then
            Error PageSelectionError.EmptySelection
        else
            let selected = HashSet<int>()
            let segments = trimmed.Split([| ','; ';' |])

            let rec processSegments index =
                if index >= segments.Length then
                    Ok (selected |> Seq.sort |> Seq.toList)
                else
                    let segment = segments[index].Trim()
                    if String.IsNullOrEmpty segment then
                        Error PageSelectionError.InvalidSyntax
                    else
                        let parts = segment.Split('-')
                        match parts with
                        | [| single |] ->
                            match tryParseNonNegativeInt (single.Trim()) with
                            | None -> Error PageSelectionError.InvalidSyntax
                            | Some page when page < 1 || page > totalPages ->
                                Error (PageSelectionError.PageOutOfRange(page, totalPages))
                            | Some page ->
                                selected.Add page |> ignore
                                if selected.Count > maximumPages then
                                    Error (PageSelectionError.TooManySelectedPages maximumPages)
                                else
                                    processSegments (index + 1)
                        | [| left; right |] ->
                            match tryParseNonNegativeInt (left.Trim()), tryParseNonNegativeInt (right.Trim()) with
                            | Some startPage, Some endPage ->
                                if startPage < 1 || startPage > totalPages then
                                    Error (PageSelectionError.PageOutOfRange(startPage, totalPages))
                                elif endPage < 1 || endPage > totalPages then
                                    Error (PageSelectionError.PageOutOfRange(endPage, totalPages))
                                elif startPage > endPage then
                                    Error PageSelectionError.InvalidSyntax
                                elif endPage - startPage + 1 > maximumPages then
                                    Error (PageSelectionError.TooManySelectedPages maximumPages)
                                else
                                    let mutable exceeded = false
                                    let mutable page = startPage
                                    while page <= endPage && not exceeded do
                                        selected.Add page |> ignore
                                        if selected.Count > maximumPages then
                                            exceeded <- true
                                        page <- page + 1
                                    if exceeded then
                                        Error (PageSelectionError.TooManySelectedPages maximumPages)
                                    else
                                        processSegments (index + 1)
                            | _ -> Error PageSelectionError.InvalidSyntax
                        | _ -> Error PageSelectionError.InvalidSyntax

            processSegments 0
