module LexScholar.Domain.Tests.NotebookDomainTests

open System
open LexScholar.Domain
open Xunit

let private docId = Guid "99999999-8888-7777-6666-555555555555"
let private otherDocId = Guid "77777777-6666-5555-4444-333333333333"

let private citation documentId pageNumber label : CitationInput =
    { DocumentId = documentId
      PageNumber = pageNumber
      Label = label }

let private validated title body citations =
    Notebook.validateInput title body citations

[<Fact; Trait("Task", "T001")>]
let ``Notebook title validation trims and enforces 1..200 chars and rejects NUL`` () =
    Assert.Equal(
        Ok { Title = "Revisão metodológica"; Body = ""; Citations = [] },
        validated "  Revisão metodológica  " "" [])

    // Exactly 200 trimmed chars is accepted; surrounding whitespace is trimmed first.
    let title200 = String('a', 200)
    Assert.Equal(
        Ok { Title = title200; Body = ""; Citations = [] },
        validated $"  {title200}  " "" [])

    Assert.Equal(Error NoteValidationError.MissingTitle, validated null "" [])
    Assert.Equal(Error NoteValidationError.MissingTitle, validated "" "" [])
    Assert.Equal(Error NoteValidationError.MissingTitle, validated "   \t  " "" [])

    Assert.Equal(
        Error NoteValidationError.TitleTooLong,
        validated (String('a', 201)) "" [])

    Assert.Equal(
        Error NoteValidationError.InvalidRequest,
        validated "Título\u0000com NUL" "" [])

[<Fact; Trait("Task", "T001")>]
let ``Notebook body validation normalizes line endings and enforces 0..100000 chars and rejects NUL`` () =
    Assert.Equal(
        Ok { Title = "Nota"; Body = "um\ndois\ntrês\nquatro"; Citations = [] },
        validated "Nota" "um\r\ndois\rtrês\nquatro" [])

    Assert.Equal(
        Ok { Title = "Nota"; Body = ""; Citations = [] },
        validated "Nota" null [])

    let body100k = String('a', 100_000)
    Assert.Equal(
        Ok { Title = "Nota"; Body = body100k; Citations = [] },
        validated "Nota" body100k [])

    Assert.Equal(
        Error NoteValidationError.BodyTooLong,
        validated "Nota" (String('a', 100_001)) [])

    // A CRLF pair counts as one normalized character at the boundary.
    let boundary = String('a', 99_999) + "\r\n"
    Assert.Equal(
        Ok { Title = "Nota"; Body = String('a', 99_999) + "\n"; Citations = [] },
        validated "Nota" boundary [])

    Assert.Equal(
        Error NoteValidationError.InvalidRequest,
        validated "Nota" "corpo\u0000com NUL" [])

[<Fact; Trait("Task", "T001")>]
let ``Notebook citation count validation accepts 0 and 50 and rejects 51`` () =
    Assert.Equal(
        Ok { Title = "Nota"; Body = ""; Citations = [] },
        validated "Nota" "" [])

    let fifty =
        [ for i in 1 .. 50 -> citation (Guid.NewGuid()) i None ]

    let fiftyResult = validated "Nota" "" fifty
    Assert.True(Result.isOk fiftyResult)
    Assert.Equal(50, (match fiftyResult with | Ok v -> v.Citations.Length | Error _ -> -1))

    let fiftyOne =
        [ for i in 1 .. 51 -> citation (Guid.NewGuid()) i None ]

    Assert.Equal(
        Error NoteValidationError.TooManyCitations,
        validated "Nota" "" fiftyOne)

[<Fact; Trait("Task", "T001")>]
let ``Notebook citation validation enforces document, page, and label bounds`` () =
    Assert.Equal(
        Error NoteValidationError.InvalidCitationDocument,
        validated "Nota" "" [ citation Guid.Empty 1 None ])

    Assert.Equal(
        Error NoteValidationError.InvalidCitationPage,
        validated "Nota" "" [ citation docId 0 None ])

    Assert.Equal(
        Error NoteValidationError.InvalidCitationPage,
        validated "Nota" "" [ citation docId -3 None ])

    // Blank labels normalize to None; supplied labels are trimmed.
    Assert.Equal(
        Ok { Title = "Nota"; Body = ""; Citations = [ citation docId 4 None ] },
        validated "Nota" "" [ citation docId 4 (Some "   ") ])

    Assert.Equal(
        Ok { Title = "Nota"; Body = ""; Citations = [ citation docId 4 None ] },
        validated "Nota" "" [ citation docId 4 (Some "") ])

    Assert.Equal(
        Ok { Title = "Nota"; Body = ""; Citations = [ citation docId 4 (Some "Definição principal") ] },
        validated "Nota" "" [ citation docId 4 (Some "  Definição principal  ") ])

    let label200 = String('b', 200)
    Assert.Equal(
        Ok { Title = "Nota"; Body = ""; Citations = [ citation docId 4 (Some label200) ] },
        validated "Nota" "" [ citation docId 4 (Some label200) ])

    Assert.Equal(
        Error NoteValidationError.CitationLabelTooLong,
        validated "Nota" "" [ citation docId 4 (Some (String('b', 201))) ])

    Assert.Equal(
        Error NoteValidationError.InvalidRequest,
        validated "Nota" "" [ citation docId 4 (Some "rótulo\u0000com NUL") ])

[<Fact; Trait("Task", "T001")>]
let ``Notebook citation validation rejects duplicate document-page pairs`` () =
    Assert.Equal(
        Error NoteValidationError.DuplicateCitation,
        validated "Nota" "" [ citation docId 4 None; citation docId 4 (Some "outro rótulo") ])

    // Same document on different pages, and different documents on the same page, are distinct.
    let ok =
        validated "Nota" "" [
            citation docId 4 None
            citation docId 5 None
            citation otherDocId 4 None
        ]

    Assert.True(Result.isOk ok)

[<Fact; Trait("Task", "T001")>]
let ``ResolvedNoteCitation contentUrl is present for available and unassociated and absent for deleted`` () =
    let stored: StoredNoteCitation =
        { DocumentId = docId
          DocumentFileName = "artigo.pdf"
          PageNumber = 4
          Label = Some "Definição principal" }

    let expectedUrl = $"/api/documents/{docId:D}/content#page=4"

    Assert.Equal(Some expectedUrl, Notebook.contentUrl CitationStatus.Available docId 4)
    Assert.Equal(Some expectedUrl, Notebook.contentUrl CitationStatus.Unassociated docId 4)
    Assert.Equal(None, Notebook.contentUrl CitationStatus.DocumentDeleted docId 4)

    for status, expectedContentUrl in [
        CitationStatus.Available, Some expectedUrl
        CitationStatus.Unassociated, Some expectedUrl
        CitationStatus.DocumentDeleted, None
    ] do
        let resolved = Notebook.resolve stored status
        Assert.Equal(docId, resolved.DocumentId)
        Assert.Equal("artigo.pdf", resolved.DocumentFileName)
        Assert.Equal(4, resolved.PageNumber)
        Assert.Equal(Some "Definição principal", resolved.Label)
        Assert.Equal(status, resolved.Status)
        Assert.Equal(expectedContentUrl, resolved.ContentUrl)

    // ProjectNote carries resolved citations with their timestamps.
    let now = DateTimeOffset.Parse "2026-12-09T18:00:00Z"
    let note: ProjectNote =
        { Id = Guid "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
          ProjectId = Guid "11111111-2222-3333-4444-555555555555"
          Title = "Revisão"
          Body = "Texto"
          Citations = [ Notebook.resolve stored CitationStatus.Available ]
          CreatedUtc = now
          UpdatedUtc = now }

    Assert.Equal("Revisão", note.Title)
    Assert.Equal(Some expectedUrl, note.Citations.Head.ContentUrl)

[<Fact; Trait("Task", "T001")>]
let ``NoteBlock parser handles headings levels 1 to 3`` () =
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Heading(1, "Um")
          NoteBlock.Heading(2, "Dois")
          NoteBlock.Heading(3, "Três") ],
        Notebook.parseBlocks "# Um\n\n## Dois\n\n### Três")

[<Fact; Trait("Task", "T001")>]
let ``NoteBlock parser groups dash and star bullet lists and separates on blank lines`` () =
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.BulletList [ "primeiro"; "segundo"; "terceiro" ]
          NoteBlock.BulletList [ "depois do branco" ] ],
        Notebook.parseBlocks "- primeiro\n* segundo\n- terceiro\n\n- depois do branco")

[<Fact; Trait("Task", "T001")>]
let ``NoteBlock parser groups blockquote lines`` () =
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Quote [ "linha um"; "linha dois" ]
          NoteBlock.Quote [ "outra citação" ] ],
        Notebook.parseBlocks "> linha um\n> linha dois\n\n> outra citação")

[<Fact; Trait("Task", "T001")>]
let ``NoteBlock parser groups multi-line paragraphs separated by blank lines`` () =
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Paragraph [ "linha um"; "linha dois" ]
          NoteBlock.Paragraph [ "novo parágrafo" ] ],
        Notebook.parseBlocks "linha um\nlinha dois\n\nnovo parágrafo")

[<Fact; Trait("Task", "T001")>]
let ``NoteBlock parser flushes blocks when the marker type changes without a blank line`` () =
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Paragraph [ "introdução" ]
          NoteBlock.BulletList [ "item" ]
          NoteBlock.Quote [ "citação" ]
          NoteBlock.Heading(2, "Seção")
          NoteBlock.Paragraph [ "fechamento" ] ],
        Notebook.parseBlocks "introdução\n- item\n> citação\n## Seção\nfechamento")

[<Fact; Trait("Task", "T001")>]
let ``NoteBlock parser preserves raw HTML and script syntax literally as plain text`` () =
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Paragraph [ "<script>alert(1)</script>" ] ],
        Notebook.parseBlocks "<script>alert(1)</script>")

    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Heading(1, "<script>alert(1)</script>") ],
        Notebook.parseBlocks "# <script>alert(1)</script>")

    Assert.Equal<NoteBlock list>(
        [ NoteBlock.BulletList [ "<img src=x onerror=alert(1)>" ]
          NoteBlock.Quote [ "<b>negrito</b> literal" ] ],
        Notebook.parseBlocks "- <img src=x onerror=alert(1)>\n> <b>negrito</b> literal")

[<Fact; Trait("Task", "T001")>]
let ``NoteBlock parser handles empty input, blank lines, CRLF, and non-heading hash lines literally`` () =
    Assert.Equal<NoteBlock list>([], Notebook.parseBlocks null)
    Assert.Equal<NoteBlock list>([], Notebook.parseBlocks "")
    Assert.Equal<NoteBlock list>([], Notebook.parseBlocks "  \n\n\t\n")
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Heading(1, "Título"); NoteBlock.Paragraph [ "corpo"; "segunda linha" ] ],
        Notebook.parseBlocks "# Título\r\n\r\ncorpo\r\nsegunda linha")
    Assert.Equal<NoteBlock list>(
        [ NoteBlock.Paragraph [ "#### Quatro níveis" ]; NoteBlock.Paragraph [ "#sem espaço" ] ],
        Notebook.parseBlocks "#### Quatro níveis\n\n#sem espaço")
