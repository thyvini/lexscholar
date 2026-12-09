module LexScholar.Domain.Tests.RetrievalDomainTests

open System
open LexScholar.Domain
open Xunit

[<Fact; Trait("Task", "T001")>]
let ``RetrievalQuery parses plain terms, quoted phrases, and trailing prefixes into safe FTS5 expressions`` () =
    match RetrievalQuery.parse """  constituicao "danos morais" responsab*  """ with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok parsed ->
        Assert.Equal("""constituicao "danos morais" responsab*""", parsed.Raw)
        Assert.Equal<QueryClause list>(
            [ QueryClause.Term "constituicao"
              QueryClause.Phrase [ "danos"; "morais" ]
              QueryClause.Prefix "responsab" ],
            parsed.Clauses)
        Assert.Equal("\"constituicao\" \"danos morais\" \"responsab\"*", parsed.FtsExpression)

[<Fact; Trait("Task", "T001")>]
let ``RetrievalQuery handles Portuguese diacritics, NFD combining marks, punctuation-heavy citations, unmatched quotes, and FTS5 operators safely`` () =
    // Legal citation with punctuation and masculine ordinal
    match RetrievalQuery.parse "art. 5º, Lei 14.133/2021 (STF)" with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok parsed ->
        Assert.Equal<QueryClause list>(
            [ QueryClause.Term "art"
              QueryClause.Term "5º"
              QueryClause.Term "Lei"
              QueryClause.Term "14"
              QueryClause.Term "133"
              QueryClause.Term "2021"
              QueryClause.Term "STF" ],
            parsed.Clauses)
        Assert.Equal("\"art\" \"5º\" \"Lei\" \"14\" \"133\" \"2021\" \"STF\"", parsed.FtsExpression)

    // FTS5 reserved keywords quoted safely so they never act as boolean/NEAR operators
    match RetrievalQuery.parse "not OR near AND column:value" with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok parsed ->
        Assert.Equal("\"not\" \"OR\" \"near\" \"AND\" \"column\" \"value\"", parsed.FtsExpression)

    // Unmatched quote falls back safely to plain terms
    match RetrievalQuery.parse "\"danos morais" with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok parsed ->
        Assert.Equal<QueryClause list>(
            [ QueryClause.Term "danos"; QueryClause.Term "morais" ],
            parsed.Clauses)
        Assert.Equal("\"danos\" \"morais\"", parsed.FtsExpression)

    // Single-character token with trailing '*' is downgraded to a plain term (no 1-char wildcard scan)
    match RetrievalQuery.parse "a* bc*" with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok parsed ->
        Assert.Equal<QueryClause list>(
            [ QueryClause.Term "a"; QueryClause.Prefix "bc" ],
            parsed.Clauses)
        Assert.Equal("\"a\" \"bc\"*", parsed.FtsExpression)

    // NFD decomposed Portuguese accent stays attached as a single token
    let nfd = "Constituic\u0327a\u0303o"
    match RetrievalQuery.parse nfd with
    | Error err -> Assert.Fail $"Expected Ok, got Error {err}"
    | Ok parsed ->
        Assert.Equal<QueryClause list>([ QueryClause.Term "Constituição" ], parsed.Clauses)
        Assert.Equal("\"Constituição\"", parsed.FtsExpression)

[<Fact; Trait("Task", "T001")>]
let ``RetrievalQuery rejects empty, oversized, punctuation-only, and over-clause queries`` () =
    Assert.Equal(Error QueryError.EmptyQuery, RetrievalQuery.parse null)
    Assert.Equal(Error QueryError.EmptyQuery, RetrievalQuery.parse "")
    Assert.Equal(Error QueryError.EmptyQuery, RetrievalQuery.parse "   \t\r\n  ")

    let maxLen = String('a', RetrievalQuery.maximumCharacters)
    Assert.True(Result.isOk (RetrievalQuery.parse maxLen))
    let overMax = String('a', RetrievalQuery.maximumCharacters + 1)
    Assert.Equal(
        Error (QueryError.QueryTooLong RetrievalQuery.maximumCharacters),
        RetrievalQuery.parse overMax)

    Assert.Equal(Error QueryError.NoSearchableTerms, RetrievalQuery.parse """... --- "" *** () /""")
    Assert.Equal(Error QueryError.NoSearchableTerms, RetrievalQuery.parse "\"   \"")

    let twentyClauses = [ 1 .. 20 ] |> List.map (fun i -> $"t{i}") |> String.concat " "
    Assert.True(Result.isOk (RetrievalQuery.parse twentyClauses))

    let twentyOneClauses = [ 1 .. 21 ] |> List.map (fun i -> $"t{i}") |> String.concat " "
    Assert.Equal(
        Error (QueryError.TooManyClauses RetrievalQuery.maximumClauses),
        RetrievalQuery.parse twentyOneClauses)

[<Fact; Trait("Task", "T001")>]
let ``PageSelection.validate deduplicates, sorts ascending, and enforces bounds`` () =
    Assert.Equal(Error PageSelectionError.EmptySelection, PageSelection.validate 120 [])
    Assert.Equal(Error (PageSelectionError.PageOutOfRange(0, 120)), PageSelection.validate 120 [ 0; 1 ])
    Assert.Equal(Error (PageSelectionError.PageOutOfRange(-3, 120)), PageSelection.validate 120 [ 1; -3 ])
    Assert.Equal(Error (PageSelectionError.PageOutOfRange(121, 120)), PageSelection.validate 120 [ 10; 121 ])

    Assert.Equal(Ok [ 3; 10; 105; 120 ], PageSelection.validate 120 [ 120; 10; 105; 10; 3; 105 ])

    // 100 unique pages succeeds even with duplicates in raw input
    let hundredWithDupes = [ 1 .. 100 ] @ [ 1; 50; 100 ]
    Assert.Equal(Ok [ 1 .. 100 ], PageSelection.validate 200 hundredWithDupes)

    // 101 unique pages is rejected
    Assert.Equal(
        Error (PageSelectionError.TooManySelectedPages PageSelection.maximumPages),
        PageSelection.validate 200 [ 1 .. 101 ])

[<Fact; Trait("Task", "T001")>]
let ``PageSelection.parseRangeExpression parses numbers and ranges and rejects malformed or inverted expressions`` () =
    Assert.Equal(
        Ok [ 1; 2; 3; 42; 105; 106; 107; 120 ],
        PageSelection.parseRangeExpression 150 " 1-3, 42; 105 - 107, 120, 42 ")

    // Exact 100-page range succeeds
    Assert.Equal(Ok [ 21 .. 120 ], PageSelection.parseRangeExpression 150 "21-120")

    // Empty / whitespace
    Assert.Equal(Error PageSelectionError.EmptySelection, PageSelection.parseRangeExpression 150 null)
    Assert.Equal(Error PageSelectionError.EmptySelection, PageSelection.parseRangeExpression 150 "   ")

    // Inverted range and malformed tokens
    for bad in [ "20-10"; "1-2-3"; "abc"; "1,,2"; ",5"; "5,"; "-5"; "10-"; "-10"; "1.5" ] do
        Assert.Equal(Error PageSelectionError.InvalidSyntax, PageSelection.parseRangeExpression 150 bad)

    // Out of range
    Assert.Equal(Error (PageSelectionError.PageOutOfRange(0, 150)), PageSelection.parseRangeExpression 150 "0-5")
    Assert.Equal(Error (PageSelectionError.PageOutOfRange(151, 150)), PageSelection.parseRangeExpression 150 "140-151")

    // Exceeds 100 unique pages (single range or combined ranges)
    Assert.Equal(
        Error (PageSelectionError.TooManySelectedPages PageSelection.maximumPages),
        PageSelection.parseRangeExpression 500 "1-101")
    Assert.Equal(
        Error (PageSelectionError.TooManySelectedPages PageSelection.maximumPages),
        PageSelection.parseRangeExpression 500 "1-60, 100-140")
