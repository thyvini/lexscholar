module LexScholar.Domain.Tests.QuestionsDomainTests

open System
open LexScholar.Domain
open Xunit

let private docA = Guid "11111111-2222-3333-4444-555555555555"
let private docB = Guid "66666666-7777-8888-9999-aaaaaaaaaaaa"

let private passage documentId fileName pageNumber text : EvidencePassage =
    { DocumentId = documentId
      OriginalFileName = fileName
      PageNumber = pageNumber
      Text = text }

let private supplied : EvidencePassage list =
    [ passage docA "lei.pdf" 7 "Texto um"
      passage docB "edital.pdf" 3 "Texto dois"
      passage docA "lei.pdf" 9 "Texto três" ]

let private containsIgnoreCase (needle: string) (haystack: string) =
    haystack.Contains(needle, StringComparison.OrdinalIgnoreCase)

[<Fact; Trait("Task", "T001")>]
let ``QuestionText create rejects blank, NUL, and overlong and normalizes`` () =
    Assert.Equal(1_000, QuestionText.maximumLength)
    Assert.Equal(Error QuestionValidationError.BlankQuestion, QuestionText.create null)
    Assert.Equal(Error QuestionValidationError.BlankQuestion, QuestionText.create "")
    Assert.Equal(Error QuestionValidationError.BlankQuestion, QuestionText.create "   \t ")
    Assert.Equal(Error QuestionValidationError.BlankQuestion, QuestionText.create "\r\n \r")
    Assert.Equal(
        Error QuestionValidationError.InvalidQuestionCharacter,
        QuestionText.create "Qual?\u0000")
    Assert.Equal(
        Error QuestionValidationError.InvalidQuestionCharacter,
        QuestionText.create "\u0000")
    Assert.Equal(
        Ok { Value = "Qual é o prazo?" },
        QuestionText.create "  Qual é o prazo?\r\n")
    Assert.Equal(
        Ok { Value = "linha1\nlinha2\nlinha3" },
        QuestionText.create "linha1\r\nlinha2\rlinha3")
    let exactly = String('a', 1_000)
    Assert.Equal(Ok { Value = exactly }, QuestionText.create $"  {exactly}  ")
    Assert.Equal(
        Error QuestionValidationError.QuestionTooLong,
        QuestionText.create (String('a', 1_001)))

[<Fact; Trait("Task", "T001")>]
let ``QuestionQuery extractTerms keeps legal tokens and drops PT/EN stop words`` () =
    Assert.Equal<string list>(
        [ "prazo"; "recurso"; "Lei"; "14.133/2021" ],
        QuestionQuery.extractTerms "Qual é o prazo para recurso na Lei 14.133/2021?")
    Assert.Equal<string list>(
        [ "deadline"; "filing"; "appeal" ],
        QuestionQuery.extractTerms "What is the deadline for filing an appeal?")
    Assert.Equal<string list>([], QuestionQuery.extractTerms "O que é?")
    Assert.Equal<string list>([], QuestionQuery.extractTerms null)
    Assert.Equal<string list>([], QuestionQuery.extractTerms "")
    // Case- and diacritic-insensitive stop words, including não/é/até/está.
    Assert.Equal<string list>(
        [ "recurso"; "disponível" ],
        QuestionQuery.extractTerms "Até quando o recurso está disponível?")
    Assert.Equal<string list>(
        [ "prazo" ],
        QuestionQuery.extractTerms "Não é QUE prazo não?")

[<Fact; Trait("Task", "T001")>]
let ``QuestionQuery extractTerms strips outer punctuation, dedupes, caps, and bounds lengths`` () =
    Assert.Equal<string list>(
        [ "prazo"; "recurso"; "art"; "principal" ],
        QuestionQuery.extractTerms "prazo? recurso! (art. principal),")
    Assert.Equal<string list>(
        [ "estado-nação"; "14.133/2021"; "arquivo.pdf" ],
        QuestionQuery.extractTerms "estado-nação 14.133/2021 arquivo.pdf")
    Assert.Equal<string list>(
        [ "Prazo"; "recurso" ],
        QuestionQuery.extractTerms "Prazo prazo PRAZO recurso")
    let long100 = String('b', 100)
    let long101 = String('c', 101)
    Assert.Equal<string list>(
        [ "bb"; long100 ],
        QuestionQuery.extractTerms $"a bb c {long100} {long101}")
    Assert.Equal<string list>(
        [ "termo01"; "termo02"; "termo03"; "termo04"; "termo05"; "termo06"; "termo07"; "termo08" ],
        QuestionQuery.extractTerms
            "termo01 termo02 termo03 termo04 termo05 termo06 termo07 termo08 termo09 termo10")

[<Fact; Trait("Task", "T001")>]
let ``EvidenceSelection filters, dedupes, trims, truncates, and caps passages`` () =
    Assert.Equal(12, EvidenceSelection.maximumPassages)
    Assert.Equal(24_000, EvidenceSelection.maximumTotalCharacters)
    Assert.Equal(2_500, EvidenceSelection.maximumPassageCharacters)
    Assert.Equal<EvidencePassage list>([], EvidenceSelection.selectPassages [])

    let valid = passage docA "lei.pdf" 7 "  texto válido  "
    let selected =
        EvidenceSelection.selectPassages
            [ passage Guid.Empty "x.pdf" 1 "sem doc"
              passage docA "lei.pdf" 0 "sem página"
              passage docA "lei.pdf" 2 "   "
              passage docA "lei.pdf" 3 null
              valid
              passage docA "lei.pdf" 7 "duplicado deve sair"
              passage docB "edital.pdf" 7 "outro doc mesma página" ]
    Assert.Equal<EvidencePassage list>(
        [ { valid with Text = "texto válido" }
          passage docB "edital.pdf" 7 "outro doc mesma página" ],
        selected)

    let longText = String('a', 3_000)
    let truncated = EvidenceSelection.selectPassages [ passage docA "lei.pdf" 1 longText ]
    Assert.Equal(1, truncated.Length)
    Assert.Equal(2_500, truncated.Head.Text.Length)
    Assert.True(truncated.Head.Text.EndsWith("…", StringComparison.Ordinal))
    Assert.Equal(String('a', 2_499) + "…", truncated.Head.Text)

[<Fact; Trait("Task", "T001")>]
let ``EvidenceSelection caps count and total characters and previews`` () =
    let many = [ for i in 1 .. 20 -> passage docA "lei.pdf" i $"texto {i}" ]
    Assert.Equal(12, (EvidenceSelection.selectPassages many).Length)

    let big = [ for i in 1 .. 10 -> passage docA "lei.pdf" i (String('a', 2_500)) ]
    let selectedBig = EvidenceSelection.selectPassages big
    Assert.Equal(9, selectedBig.Length)
    Assert.Equal(22_500, selectedBig |> List.sumBy (fun p -> p.Text.Length))

    Assert.Equal<EvidencePreviewItem list>(
        [ { DocumentId = docA; FileName = "lei.pdf"; PageNumber = 7 }
          { DocumentId = docB; FileName = "edital.pdf"; PageNumber = 3 }
          { DocumentId = docA; FileName = "lei.pdf"; PageNumber = 9 } ],
        EvidenceSelection.previewOf supplied)

[<Fact; Trait("Task", "T001")>]
let ``QaCitation contentUrl mirrors Notebook unless deleted and entry shapes hold`` () =
    let url = $"/api/documents/{docA:D}/content#page=7"
    Assert.Equal(Some url, QaCitation.contentUrl docA 7 CitationStatus.Available)
    Assert.Equal(Some url, QaCitation.contentUrl docA 7 CitationStatus.Unassociated)
    Assert.Equal(None, QaCitation.contentUrl docA 7 CitationStatus.DocumentDeleted)

    let now = DateTimeOffset.Parse "2026-12-14T12:00:00Z"
    let coverage: QaCoverageSnapshot =
        { TotalDocuments = 5
          IndexedDocuments = 3
          PendingDocuments = 1
          FailedDocuments = 1
          UnreadablePages = 2 }
    let provenance: QaProvenance =
        { ProviderLabel = "Gemini"
          ServiceHost = "generativelanguage.googleapis.com"
          Model = "gemini-test"
          InspectedPassageCount = 3
          InspectedDocumentCount = 2 }
    let stored: StoredQaEntry =
        { Id = Guid "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"
          Scope = RetrievalScope.Library
          ScopeDocumentFileName = None
          Question = "Qual é o prazo?"
          InsufficientEvidence = false
          Points =
            [ { Text = "O prazo é de 30 dias."
                Citations =
                  [ { DocumentId = docA; OriginalFileName = "lei.pdf"; PageNumber = 7 } ] } ]
          DroppedCitationsCount = 1
          Coverage = coverage
          Provenance = provenance
          CreatedUtc = now }
    Assert.Equal("Qual é o prazo?", stored.Question)
    Assert.Equal(RetrievalScope.Library, stored.Scope)

    let resolved: ResolvedQaEntry =
        { Id = stored.Id
          Scope = RetrievalScope.Document docA
          ScopeDocumentFileName = Some "lei.pdf"
          Question = stored.Question
          InsufficientEvidence = stored.InsufficientEvidence
          Points =
            [ { Text = "O prazo é de 30 dias."
                Citations =
                  [ { DocumentId = docA
                      OriginalFileName = "lei.pdf"
                      PageNumber = 7
                      Status = CitationStatus.Available
                      ContentUrl = Some url } ] } ]
          DroppedCitationsCount = stored.DroppedCitationsCount
          Coverage = coverage
          Provenance = provenance
          CreatedUtc = now }
    Assert.Equal(Some url, resolved.Points.Head.Citations.Head.ContentUrl)
    Assert.Equal(RetrievalScope.Document docA, resolved.Scope)

[<Fact; Trait("Task", "T001")>]
let ``QaPrompt buildMessages is PT-BR strict JSON with numbered passages`` () =
    let question = QuestionText.create "Qual é o prazo para recurso?" |> function Ok q -> q | Error _ -> failwith "valid question"
    let messages = QaPrompt.buildMessages question supplied
    Assert.Equal(2, messages.Length)
    let system = messages.Head |> snd
    let user = messages |> List.last |> snd
    Assert.Equal("system", fst messages.Head)
    Assert.Equal("user", fst (List.last messages))
    Assert.True(containsIgnoreCase "português brasileiro" system, system)
    Assert.True(containsIgnoreCase "insufficientEvidence" system, system)
    Assert.True(containsIgnoreCase "\"insufficientEvidence\": true" system, system)
    Assert.True(system.Contains("\"points\"") && system.Contains("\"passages\""), system)
    Assert.True(containsIgnoreCase "nunca invente" system, system)
    Assert.True(containsIgnoreCase "[1]" system, system)
    Assert.True(user.Contains("Qual é o prazo para recurso?"), user)
    Assert.True(user.Contains("[1] (lei.pdf, p. 7)\nTexto um"), user)
    Assert.True(user.Contains("[2] (edital.pdf, p. 3)\nTexto dois"), user)
    Assert.True(user.Contains("[3] (lei.pdf, p. 9)\nTexto três"), user)

    let emptyQuestion = { Value = "Sem evidência?" }
    let emptyUser = QaPrompt.buildMessages emptyQuestion [] |> List.last |> snd
    Assert.True(emptyUser.Contains("Sem evidência?"), emptyUser)
    Assert.False(emptyUser.Contains("[1]"))

[<Fact; Trait("Task", "T001")>]
let ``QaResponseParser maps valid citations, dedupes per point, and strips fences`` () =
    let raw =
        "```json\n{\"insufficientEvidence\":false,\"points\":[{\"text\":\"  Primeiro.  \",\"passages\":[2,1,2]},{\"text\":\"Segundo.\",\"passages\":[3]}]}\n```"
    let expected: ParsedQaAnswer =
        { InsufficientEvidence = false
          Points =
            [ { Text = "Primeiro."
                Citations =
                  [ { DocumentId = docB; OriginalFileName = "edital.pdf"; PageNumber = 3 }
                    { DocumentId = docA; OriginalFileName = "lei.pdf"; PageNumber = 7 } ] }
              { Text = "Segundo."
                Citations = [ { DocumentId = docA; OriginalFileName = "lei.pdf"; PageNumber = 9 } ] } ]
          DroppedCitationsCount = 0 }
    Assert.Equal(Ok expected, QaResponseParser.parse supplied raw)

    let rawPlain = """{"insufficientEvidence":true,"points":[{"text":"  ","passages":[1]},{"text":"Parcial.","passages":[]}]}"""
    Assert.Equal(
        Ok
            { InsufficientEvidence = true
              Points = [ { Text = "Parcial."; Citations = [] } ]
              DroppedCitationsCount = 0 },
        QaResponseParser.parse supplied rawPlain)

[<Fact; Trait("Task", "T001")>]
let ``QaResponseParser drops invalid citations counting them and never fabricates`` () =
    let raw =
        """{"insufficientEvidence":false,"points":[{"text":"Ponto.","passages":[0,4,2,-1,"1",1.5,true,null,2,9999999999]}]}"""
    let expected: ParsedQaAnswer =
        { InsufficientEvidence = false
          Points =
            [ { Text = "Ponto."
                Citations = [ { DocumentId = docB; OriginalFileName = "edital.pdf"; PageNumber = 3 } ] } ]
          DroppedCitationsCount = 8 }
    Assert.Equal(Ok expected, QaResponseParser.parse supplied raw)

[<Fact; Trait("Task", "T001")>]
let ``QaResponseParser classifies empty, invalid, missing, and no-points errors`` () =
    Assert.Equal(Error QaResponseParseError.EmptyResponse, QaResponseParser.parse supplied null)
    Assert.Equal(Error QaResponseParseError.EmptyResponse, QaResponseParser.parse supplied "  \n ")
    Assert.Equal(Error QaResponseParseError.EmptyResponse, QaResponseParser.parse supplied "```json\n```")
    Assert.Equal(Error QaResponseParseError.InvalidJson, QaResponseParser.parse supplied "não é json")
    Assert.Equal(Error QaResponseParseError.InvalidJson, QaResponseParser.parse supplied "{")
    Assert.Equal(Error QaResponseParseError.MissingFields, QaResponseParser.parse supplied "{}")
    Assert.Equal(
        Error QaResponseParseError.MissingFields,
        QaResponseParser.parse supplied """{"insufficientEvidence":false}""")
    Assert.Equal(
        Error QaResponseParseError.MissingFields,
        QaResponseParser.parse supplied """{"points":[]}""")
    Assert.Equal(
        Error QaResponseParseError.MissingFields,
        QaResponseParser.parse supplied """{"insufficientEvidence":"false","points":[]}""")
    Assert.Equal(
        Error QaResponseParseError.MissingFields,
        QaResponseParser.parse supplied """{"insufficientEvidence":false,"points":{}}""")
    Assert.Equal(
        Error QaResponseParseError.NoPointsWhenSufficient,
        QaResponseParser.parse supplied """{"insufficientEvidence":false,"points":[]}""")
    Assert.Equal(
        Error QaResponseParseError.NoPointsWhenSufficient,
        QaResponseParser.parse supplied """{"insufficientEvidence":false,"points":[{"text":"  ","passages":[1]}]}""")
    Assert.Equal(
        Ok { InsufficientEvidence = true; Points = []; DroppedCitationsCount = 0 },
        QaResponseParser.parse supplied """{"insufficientEvidence":true,"points":[]}""")
