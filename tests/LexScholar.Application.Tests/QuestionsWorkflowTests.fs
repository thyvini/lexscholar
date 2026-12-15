module LexScholar.Application.Tests.QuestionsWorkflowTests

open System
open System.Threading
open System.Threading.Tasks
open LexScholar.Application
open LexScholar.Domain
open Xunit

module QaApp = LexScholar.Application.Questions

// --- Fixtures ---------------------------------------------------------------

let private t0 = DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero)
let private t1 = DateTimeOffset(2026, 12, 14, 11, 0, 0, TimeSpan.Zero)
let private t2 = DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero)
let private t3 = DateTimeOffset(2026, 12, 14, 13, 0, 0, TimeSpan.Zero)

let private projectA = Guid("11111111-1111-1111-1111-111111111111")
let private unknownProject = Guid("99999999-9999-9999-9999-999999999999")
let private docA = Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
let private docB = Guid("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
let private docC = Guid("cccccccc-cccc-cccc-cccc-cccccccccccc")
let private docPending = Guid("dddddddd-dddd-dddd-dddd-dddddddddddd")
let private unknownDoc = Guid("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee")

let private coverage : ScopeIndexCoverage =
    { TotalDocuments = 5
      IndexedDocuments = 3
      PendingDocuments = 1
      FailedDocuments = 1
      UnreadablePages = 2
      DocumentsWithUnreadablePages = 1
      FullyUnreadableDocuments = 0 }

let private snapshot : QaCoverageSnapshot =
    { TotalDocuments = 5
      IndexedDocuments = 3
      PendingDocuments = 1
      FailedDocuments = 1
      UnreadablePages = 2 }

let private libraryDocument id name : LibraryDocument =
    { Id = id
      Sha256 = String('a', 64)
      StorageKey = $"{id:D}.pdf"
      OriginalFileName = name
      ByteLength = 100L
      PageCount = 20
      ImportedUtc = t0 }

let private hit documentId fileName pageNumber : RetrievedPassage =
    { DocumentId = documentId
      OriginalFileName = fileName
      PageCount = 20
      PageNumber = pageNumber
      Score = 0.0
      Snippet = [] }

let private pageContent documentId fileName pageNumber text : IndexedPageContent =
    { DocumentId = documentId
      OriginalFileName = fileName
      PageNumber = pageNumber
      Text = text }

type private RetrievalFake =
    { Projects: Set<Guid>
      Documents: Set<Guid>
      mutable SearchCalls: (RetrievalScope * string * int * int) list
      mutable PageTextCalls: (Guid * int) list list
      mutable CoverageCalls: int
      SearchHits: Map<string, RetrievedPassage list>
      Pages: Map<Guid * int, IndexedPageContent> }

let private makeRetrievalStore fake : Retrieval.Store =
    { ProjectExists = fun id -> fake.Projects.Contains id
      DocumentExists = fun id -> fake.Documents.Contains id
      Search =
        fun scope parsed limit offset ->
            fake.SearchCalls <- fake.SearchCalls @ [ (scope, parsed.Raw, limit, offset) ]

            let hits =
                fake.SearchHits |> Map.tryFind parsed.Raw |> Option.defaultValue []

            { Hits = hits
              TotalHits = hits.Length
              Limit = limit
              Offset = offset
              Coverage = coverage }
      GetDocumentIndex = fun _ -> None
      GetScopeCoverage =
        fun _ ->
            fake.CoverageCalls <- fake.CoverageCalls + 1
            coverage
      GetPageTexts =
        fun refs ->
            fake.PageTextCalls <- fake.PageTextCalls @ [ refs ]

            refs
            |> List.choose (fun r -> fake.Pages |> Map.tryFind r) }

let private makeRetrieval projects documents searchHits pages =
    let fake =
        { Projects = projects
          Documents = documents
          SearchCalls = []
          PageTextCalls = []
          CoverageCalls = 0
          SearchHits = searchHits
          Pages = pages }

    fake, makeRetrievalStore fake

type private QaFake =
    { mutable Entries: StoredQaEntry list
      mutable Inserted: StoredQaEntry list
      mutable Deleted: Guid list
      ProjectDocs: Map<Guid, Set<Guid>>
      LibraryDocs: Map<Guid, LibraryDocument>
      Pending: Set<Guid> }

let private makeQaStore fake : QaApp.QaStore =
    { ListEntries =
        fun scopeFilter ->
            fake.Entries
            |> List.filter (fun e ->
                match scopeFilter with
                | None -> true
                | Some scope -> e.Scope = scope)
      FindEntry = fun id -> fake.Entries |> List.tryFind (fun e -> e.Id = id)
      InsertEntry =
        fun entry ->
            fake.Inserted <- fake.Inserted @ [ entry ]
            fake.Entries <- fake.Entries @ [ entry ]
      DeleteEntry =
        fun id ->
            if fake.Entries |> List.exists (fun e -> e.Id = id) then
                fake.Deleted <- fake.Deleted @ [ id ]
                fake.Entries <- fake.Entries |> List.filter (fun e -> e.Id <> id)
                true
            else
                false
      ProjectDocuments =
        fun projectId -> fake.ProjectDocs |> Map.tryFind projectId |> Option.defaultValue Set.empty
      LibraryDocuments = fun () -> fake.LibraryDocs
      IsPendingDeletion = fun id -> fake.Pending.Contains id }

let private makeQa entries projectDocs libraryDocs pending =
    let fake =
        { Entries = entries
          Inserted = []
          Deleted = []
          ProjectDocs = projectDocs
          LibraryDocs = libraryDocs
          Pending = pending }

    fake, makeQaStore fake

let private storedCitation documentId fileName pageNumber : StoredAnswerCitation =
    { DocumentId = documentId
      OriginalFileName = fileName
      PageNumber = pageNumber }

let private storedPoint text citations : StoredAnswerPoint = { Text = text; Citations = citations }

let private provenance : QaProvenance =
    { ProviderLabel = "Gemini"
      ServiceHost = "generativelanguage.googleapis.com"
      Model = "gemini-test"
      InspectedPassageCount = 1
      InspectedDocumentCount = 1 }

let private storedEntry id scope question points created : StoredQaEntry =
    { Id = id
      Scope = scope
      ScopeDocumentFileName =
        match scope with
        | RetrievalScope.Document docId when docId = docA -> Some "lei.pdf"
        | _ -> None
      Question = question
      InsufficientEvidence = false
      Points = points
      DroppedCitationsCount = 0
      Coverage = snapshot
      Provenance = provenance
      CreatedUtc = created }

let private passage documentId fileName pageNumber text : EvidencePassage =
    { DocumentId = documentId
      OriginalFileName = fileName
      PageNumber = pageNumber
      Text = text }

let private prepared passages : QaApp.PreparedEvidence =
    { Question = { Value = "Qual é o prazo?" }
      Scope = RetrievalScope.Library
      ScopeDocumentFileName = None
      Passages = passages
      Coverage = snapshot }

let private unwrap result =
    match result with
    | Ok value -> value
    | Error err -> failwith $"Expected Ok, got Error {err}"

let private preparedReady result =
    match unwrap result with
    | QaApp.EvidencePreparation.Ready ready -> ready
    | QaApp.EvidencePreparation.NoEvidence _ -> failwith "Expected Ready"

// --- prepareEvidence: validation and scope -----------------------------------

[<Fact; Trait("Task", "T002")>]
let ``prepareEvidence rejects blank, NUL and overlong questions before any scope or retrieval work`` () =
    let fake, retrievalStore =
        makeRetrieval Set.empty Set.empty Map.empty Map.empty

    let _, qaStore = makeQa [] Map.empty Map.empty Set.empty

    Assert.Equal(
        Error (QaApp.QaError.InvalidQuestion QuestionValidationError.BlankQuestion),
        QaApp.prepareEvidence retrievalStore qaStore RetrievalScope.Library "   ")
    Assert.Equal(
        Error (QaApp.QaError.InvalidQuestion QuestionValidationError.InvalidQuestionCharacter),
        QaApp.prepareEvidence retrievalStore qaStore RetrievalScope.Library "prazo?\u0000")
    Assert.Equal(
        Error (QaApp.QaError.InvalidQuestion QuestionValidationError.QuestionTooLong),
        QaApp.prepareEvidence retrievalStore qaStore RetrievalScope.Library (String('a', 1_001)))
    // Invalid question beats an unknown project too.
    Assert.Equal(
        Error (QaApp.QaError.InvalidQuestion QuestionValidationError.BlankQuestion),
        QaApp.prepareEvidence retrievalStore qaStore (RetrievalScope.Project unknownProject) "")
    Assert.Empty(fake.SearchCalls)
    Assert.Equal(0, fake.CoverageCalls)

[<Fact; Trait("Task", "T002")>]
let ``prepareEvidence rejects unknown project, unknown document and pending-deletion document scope`` () =
    let _, retrievalStore =
        makeRetrieval
            (Set.ofList [ projectA ])
            (Set.ofList [ docA; docPending ])
            Map.empty
            Map.empty

    let _, qaStore =
        makeQa [] Map.empty (Map.ofList [ docA, libraryDocument docA "lei.pdf" ]) (Set.singleton docPending)

    Assert.Equal(
        Error QaApp.QaError.ProjectNotFound,
        QaApp.prepareEvidence retrievalStore qaStore (RetrievalScope.Project unknownProject) "prazo")
    Assert.Equal(
        Error QaApp.QaError.DocumentNotFound,
        QaApp.prepareEvidence retrievalStore qaStore (RetrievalScope.Document unknownDoc) "prazo")
    Assert.Equal(
        Error QaApp.QaError.DocumentNotFound,
        QaApp.prepareEvidence retrievalStore qaStore (RetrievalScope.Document docPending) "prazo")

[<Fact; Trait("Task", "T002")>]
let ``prepareEvidence short-circuits NoEvidence for zero searchable terms and for no matches, with coverage and no retrieval for zero terms`` () =
    // Zero-term question: stop words / single letters only.
    let fake, retrievalStore = makeRetrieval Set.empty (Set.ofList [ docA ]) Map.empty Map.empty
    let _, qaStore = makeQa [] Map.empty Map.empty Set.empty

    Assert.Equal(
        Ok (QaApp.EvidencePreparation.NoEvidence snapshot),
        QaApp.prepareEvidence retrievalStore qaStore RetrievalScope.Library "O que é?")
    Assert.Empty(fake.SearchCalls)
    Assert.Equal(1, fake.CoverageCalls)

    // Terms exist but nothing matches: AND then each individual term is tried.
    let fake2, retrievalStore2 = makeRetrieval Set.empty Set.empty Map.empty Map.empty

    Assert.Equal(
        Ok (QaApp.EvidencePreparation.NoEvidence snapshot),
        QaApp.prepareEvidence retrievalStore2 qaStore RetrievalScope.Library "prazo recurso")
    Assert.Equal<string list>(
        [ "prazo recurso"; "prazo"; "recurso" ],
        fake2.SearchCalls |> List.map (fun (_, raw, _, _) -> raw))

[<Fact; Trait("Task", "T002")>]
let ``prepareEvidence adopts AND hits, runs multi-term fallback ranking, and excludes pending-deletion documents`` () =
    // Fallback ranking: docA p7 matches alpha+beta, docB p3 matches beta+gamma,
    // docC p1 matches alpha only, pending doc matches alpha+gamma but is excluded.
    let pages =
        Map.ofList
            [ (docA, 7), pageContent docA "content-a.pdf" 7 "texto A7"
              (docB, 3), pageContent docB "content-b.pdf" 3 "texto B3"
              (docC, 1), pageContent docC "content-c.pdf" 1 "texto C1"
              (docPending, 2), pageContent docPending "content-p.pdf" 2 "texto P2" ]

    let searchHits =
        Map.ofList
            [ "alpha beta gamma", []
              "alpha beta", []
              "alpha",
              [ hit docC "content-c.pdf" 1
                hit docA "content-a.pdf" 7
                hit docPending "content-p.pdf" 2 ]
              "beta", [ hit docA "content-a.pdf" 7; hit docB "content-b.pdf" 3 ]
              "gamma", [ hit docB "content-b.pdf" 3; hit docPending "content-p.pdf" 2 ] ]

    let fake, retrievalStore = makeRetrieval Set.empty Set.empty searchHits pages

    let _, qaStore =
        makeQa
            []
            Map.empty
            (Map.ofList
                [ docA, libraryDocument docA "library-a.pdf"
                  docB, libraryDocument docB "library-b.pdf" ])
            (Set.singleton docPending)

    let ready =
        preparedReady (QaApp.prepareEvidence retrievalStore qaStore RetrievalScope.Library "alpha beta gamma?")

    // AND first (up to 6 terms, limit 12), then individual terms (limit 12 each).
    Assert.Equal<string list>(
        [ "alpha beta gamma"; "alpha"; "beta"; "gamma" ],
        fake.SearchCalls |> List.map (fun (_, raw, _, _) -> raw))
    Assert.True(fake.SearchCalls |> List.forall (fun (_, _, limit, offset) -> limit = 12 && offset = 0))

    Assert.Equal<(Guid * int) list>(
        [ (docA, 7); (docB, 3); (docC, 1) ],
        ready.Passages |> List.map (fun p -> (p.DocumentId, p.PageNumber)))
    // File names come from the library map when present, else the page content.
    Assert.Equal<string list>(
        [ "library-a.pdf"; "library-b.pdf"; "content-c.pdf" ],
        ready.Passages |> List.map (fun p -> p.OriginalFileName))
    Assert.Equal<string list>(
        [ "texto A7"; "texto B3"; "texto C1" ],
        ready.Passages |> List.map (fun p -> p.Text))
    Assert.Equal(snapshot, ready.Coverage)
    Assert.Equal(RetrievalScope.Library, ready.Scope)
    Assert.Equal(None, ready.ScopeDocumentFileName)
    Assert.Equal("alpha beta gamma?", ready.Question.Value)

[<Fact; Trait("Task", "T002")>]
let ``prepareEvidence snapshots document-scope file name, prefers library file names, and skips fallback for one term`` () =
    let pages = Map.ofList [ (docA, 7), pageContent docA "content-a.pdf" 7 "texto A7" ]

    let searchHits =
        Map.ofList [ "prazo", [ hit docA "stale-hit.pdf" 7 ] ]

    let fake, retrievalStore =
        makeRetrieval (Set.ofList [ projectA ]) (Set.ofList [ docA ]) searchHits pages

    let _, qaStore =
        makeQa [] Map.empty (Map.ofList [ docA, libraryDocument docA "lei.pdf" ]) Set.empty

    let ready =
        preparedReady (
            QaApp.prepareEvidence retrievalStore qaStore (RetrievalScope.Document docA) "Qual é o prazo?")

    Assert.Equal(1, fake.SearchCalls.Length)
    Assert.Equal(Some "lei.pdf", ready.ScopeDocumentFileName)
    Assert.Equal(RetrievalScope.Document docA, ready.Scope)
    Assert.Equal("lei.pdf", ready.Passages.Head.OriginalFileName)

[<Fact; Trait("Task", "T002")>]
let ``prepareEvidence does not fall back when the AND query already returns at least maximumPassages hits`` () =
    let hits = [ for page in 1..13 -> hit docA "lei.pdf" page ]

    let pages =
        Map.ofList [ for page in 1..13 -> (docA, page), pageContent docA "lei.pdf" page $"texto {page}" ]

    let fake, retrievalStore =
        makeRetrieval Set.empty Set.empty (Map.ofList [ "alpha beta", hits ]) pages

    let _, qaStore = makeQa [] Map.empty Map.empty Set.empty

    let ready = preparedReady (QaApp.prepareEvidence retrievalStore qaStore RetrievalScope.Library "alpha beta")

    Assert.Equal(1, fake.SearchCalls.Length)
    Assert.Equal(12, ready.Passages.Length)
    Assert.Equal<int list>([ 1..12 ], ready.Passages |> List.map (fun p -> p.PageNumber))

// --- verifyApprovedPassages ---------------------------------------------------

[<Fact; Trait("Task", "T002")>]
let ``verifyApprovedPassages accepts only the exact non-empty distinct passage set`` () =
    let prepared = prepared [ passage docA "a.pdf" 7 "A7"; passage docB "b.pdf" 3 "B3" ]

    Assert.Equal(Some prepared.Passages, QaApp.verifyApprovedPassages prepared [ (docB, 3); (docA, 7) ])
    Assert.Equal(None, QaApp.verifyApprovedPassages prepared [])
    Assert.Equal(None, QaApp.verifyApprovedPassages prepared [ (docA, 7); (docA, 7) ])
    Assert.Equal(None, QaApp.verifyApprovedPassages prepared [ (docA, 7) ])
    Assert.Equal(None, QaApp.verifyApprovedPassages prepared [ (docA, 7); (docB, 3); (docC, 1) ])
    Assert.Equal(None, QaApp.verifyApprovedPassages prepared [ (docA, 8); (docB, 3) ])
    // More than maximumPassages can never match a prepared set (sanity bound).
    Assert.Equal(
        None,
        QaApp.verifyApprovedPassages prepared [ for i in 1..13 -> (docA, i) ])

// --- ask ----------------------------------------------------------------------

type private ChatCompletion =
    Summarize.ChatMessage list -> CancellationToken -> Task<Result<string, Summarize.ServiceError>>

let private askContext (complete: ChatCompletion) : QaApp.AskContext =
    { ProviderLabel = "Gemini"
      ServiceHost = "generativelanguage.googleapis.com"
      Model = "gemini-test"
      Complete = complete
      NewId = fun () -> Guid "11111111-2222-3333-4444-555555555555"
      Now = fun () -> t2 }

let private okComplete output : Summarize.ChatMessage list -> CancellationToken -> Task<Result<string, Summarize.ServiceError>> =
    fun _ _ -> Task.FromResult(Ok output)

[<Fact; Trait("Task", "T002")>]
let ``ask builds grounded messages, drops fabricated citations, stamps provenance, inserts and resolves`` () =
    task {
        let prepared =
            { prepared [ passage docA "lei.pdf" 7 "Texto sete"; passage docA "lei.pdf" 9 "Texto nove" ] with
                Question = { Value = "Qual é o prazo?" } }

        let mutable captured: Summarize.ChatMessage list = []

        let complete: ChatCompletion =
            fun messages _ ->
                captured <- messages
                Task.FromResult(
                    Ok """{"insufficientEvidence":false,"points":[{"text":"O prazo é de 30 dias.","passages":[1,99,2,2]}]}""")

        let fake, qaStore =
            makeQa [] Map.empty (Map.ofList [ docA, libraryDocument docA "lei.pdf" ]) Set.empty

        let! result = QaApp.ask qaStore (askContext complete) prepared CancellationToken.None

        let entry = unwrap result
        Assert.Equal("system", captured.Head.Role)
        Assert.Equal("user", captured[1].Role)
        Assert.True(captured[1].Content.Contains("Qual é o prazo?"))
        Assert.True(captured[1].Content.Contains("[1] (lei.pdf, p. 7)"))
        Assert.True(captured[1].Content.Contains("[2] (lei.pdf, p. 9)"))

        Assert.Equal(1, fake.Inserted.Length)
        let stored = fake.Inserted.Head
        Assert.Equal(stored.Id, entry.Id)
        Assert.Equal(Guid "11111111-2222-3333-4444-555555555555", stored.Id)
        Assert.Equal(t2, stored.CreatedUtc)
        Assert.Equal(RetrievalScope.Library, stored.Scope)
        Assert.Equal("Qual é o prazo?", stored.Question)
        Assert.False(stored.InsufficientEvidence)
        Assert.Equal(1, stored.Points.Length)
        Assert.Equal("O prazo é de 30 dias.", stored.Points.Head.Text)
        // Passage 99 was fabricated and dropped; duplicate 2 is deduplicated.
        Assert.Equal(1, stored.DroppedCitationsCount)
        Assert.Equal<(Guid * int) list>(
            [ (docA, 7); (docA, 9) ],
            stored.Points.Head.Citations |> List.map (fun c -> (c.DocumentId, c.PageNumber)))
        Assert.Equal("Gemini", stored.Provenance.ProviderLabel)
        Assert.Equal("generativelanguage.googleapis.com", stored.Provenance.ServiceHost)
        Assert.Equal("gemini-test", stored.Provenance.Model)
        Assert.Equal(2, stored.Provenance.InspectedPassageCount)
        Assert.Equal(1, stored.Provenance.InspectedDocumentCount)
        Assert.Equal(snapshot, stored.Coverage)
        // Resolved view: library scope + present document -> Available with URL.
        Assert.Equal(CitationStatus.Available, entry.Points.Head.Citations.Head.Status)
        Assert.Equal(
            Some $"/api/documents/{docA:D}/content#page=7",
            entry.Points.Head.Citations.Head.ContentUrl)
        return ()
    }

[<Fact; Trait("Task", "T002")>]
let ``ask persists insufficientEvidence answers with empty points`` () =
    task {
        let prepared = prepared [ passage docA "lei.pdf" 7 "Texto sete" ]
        let _, qaStore = makeQa [] Map.empty (Map.ofList [ docA, libraryDocument docA "lei.pdf" ]) Set.empty

        let! result =
            QaApp.ask
                qaStore
                (askContext (okComplete """{"insufficientEvidence":true,"points":[]}"""))
                prepared
                CancellationToken.None

        let entry = unwrap result
        Assert.True(entry.InsufficientEvidence)
        Assert.Empty(entry.Points)
        Assert.Equal(0, entry.DroppedCitationsCount)
        return ()
    }

[<Fact; Trait("Task", "T002")>]
let ``ask maps service failures and unusable output without inserting`` () =
    task {
        let prepared = prepared [ passage docA "lei.pdf" 7 "Texto sete" ]

        let fake, qaStore = makeQa [] Map.empty Map.empty Set.empty

        let failing: ChatCompletion =
            fun _ _ -> Task.FromResult(Error (Summarize.ServiceError.RateLimited None))

        let! serviceResult = QaApp.ask qaStore (askContext failing) prepared CancellationToken.None
        Assert.Equal(
            Error (QaApp.QaError.ServiceFailure (Summarize.ServiceError.RateLimited None)),
            serviceResult)
        Assert.Empty(fake.Inserted)

        let! unusableResult =
            QaApp.ask qaStore (askContext (okComplete "não é json")) prepared CancellationToken.None

        Assert.Equal(Error QaApp.QaError.UnusableOutput, unusableResult)
        Assert.Empty(fake.Inserted)
        return ()
    }

[<Fact; Trait("Task", "T002")>]
let ``ask returns Cancelled and does not insert when cancellation fires during or before the service call`` () =
    task {
        let prepared = prepared [ passage docA "lei.pdf" 7 "Texto sete" ]
        let valid = """{"insufficientEvidence":false,"points":[{"text":"Ponto.","passages":[1]}]}"""

        // Cancellation during the call: the fake cancels the source and still answers.
        use cts = new CancellationTokenSource()

        let cancelling: ChatCompletion =
            fun _ _ ->
                cts.Cancel()
                Task.FromResult(Ok valid)

        let fake, qaStore = makeQa [] Map.empty Map.empty Set.empty
        let! during = QaApp.ask qaStore (askContext cancelling) prepared cts.Token
        Assert.Equal(Error QaApp.QaError.Cancelled, during)
        Assert.Empty(fake.Inserted)

        // Cancellation surfaced as OperationCanceledException from the capability.
        use cts2 = new CancellationTokenSource()

        let throwing: ChatCompletion =
            fun _ _ -> Task.FromException<Result<string, Summarize.ServiceError>>(OperationCanceledException())

        let! thrown = QaApp.ask qaStore (askContext throwing) prepared cts2.Token
        Assert.Equal(Error QaApp.QaError.Cancelled, thrown)
        Assert.Empty(fake.Inserted)

        // Already cancelled before the call: the service is never invoked.
        use cts3 = new CancellationTokenSource()
        cts3.Cancel()
        let mutable calls = 0

        let counting: ChatCompletion =
            fun _ _ ->
                calls <- calls + 1
                Task.FromResult(Ok valid)

        let! before = QaApp.ask qaStore (askContext counting) prepared cts3.Token
        Assert.Equal(Error QaApp.QaError.Cancelled, before)
        Assert.Equal(0, calls)
        Assert.Empty(fake.Inserted)
        return ()
    }

// --- History: listing, resolution, find/delete --------------------------------

[<Fact; Trait("Task", "T002")>]
let ``listEntries verifies the scope filter, filters entries, orders CreatedUtc DESC then Id ASC`` () =
    let id1 = Guid("00000000-0000-0000-0000-000000000001")
    let id2 = Guid("00000000-0000-0000-0000-000000000002")
    let id3 = Guid("00000000-0000-0000-0000-000000000003")
    let idDoc = Guid("00000000-0000-0000-0000-000000000004")

    let entries =
        [ storedEntry id2 (RetrievalScope.Project projectA) "segunda" [] t1
          storedEntry idDoc (RetrievalScope.Document docA) "documento" [] t0
          storedEntry id3 RetrievalScope.Library "nova" [] t2
          storedEntry id1 (RetrievalScope.Project projectA) "primeira" [] t1 ]

    let _, retrievalStore =
        makeRetrieval (Set.ofList [ projectA ]) (Set.ofList [ docA ]) Map.empty Map.empty

    let _, qaStore = makeQa entries Map.empty Map.empty Set.empty

    let all = unwrap (QaApp.listEntries retrievalStore qaStore None)
    Assert.Equal<Guid list>([ id3; id1; id2; idDoc ], all |> List.map (fun e -> e.Id))

    let projectOnly =
        unwrap (QaApp.listEntries retrievalStore qaStore (Some (RetrievalScope.Project projectA)))

    Assert.Equal<Guid list>([ id1; id2 ], projectOnly |> List.map (fun e -> e.Id))

    let documentOnly =
        unwrap (QaApp.listEntries retrievalStore qaStore (Some (RetrievalScope.Document docA)))

    Assert.Equal<Guid list>([ idDoc ], documentOnly |> List.map (fun e -> e.Id))
    Assert.Equal(Some "lei.pdf", documentOnly.Head.ScopeDocumentFileName)

    Assert.Equal(
        Error QaApp.QaError.ProjectNotFound,
        QaApp.listEntries retrievalStore qaStore (Some (RetrievalScope.Project unknownProject)))
    Assert.Equal(
        Error QaApp.QaError.DocumentNotFound,
        QaApp.listEntries retrievalStore qaStore (Some (RetrievalScope.Document unknownDoc)))

    // A pending-deletion document scope is also not found.
    let _, pendingQaStore = makeQa entries Map.empty Map.empty (Set.singleton docA)

    Assert.Equal(
        Error QaApp.QaError.DocumentNotFound,
        QaApp.listEntries retrievalStore pendingQaStore (Some (RetrievalScope.Document docA)))

[<Fact; Trait("Task", "T002")>]
let ``resolveCitation marks Available, Unassociated and DocumentDeleted dynamically`` () =
    let libraryDocs =
        Map.ofList [ docA, libraryDocument docA "a.pdf"; docB, libraryDocument docB "b.pdf" ]

    let projectDocs = Set.ofList [ docA ]

    let available =
        QaApp.resolveCitation
            (RetrievalScope.Project projectA)
            projectDocs
            libraryDocs
            (storedCitation docA "snapshot-a.pdf" 2)

    Assert.Equal(CitationStatus.Available, available.Status)
    Assert.Equal(Some $"/api/documents/{docA:D}/content#page=2", available.ContentUrl)
    Assert.Equal("snapshot-a.pdf", available.OriginalFileName)

    let unassociated =
        QaApp.resolveCitation
            (RetrievalScope.Project projectA)
            projectDocs
            libraryDocs
            (storedCitation docB "snapshot-b.pdf" 3)

    Assert.Equal(CitationStatus.Unassociated, unassociated.Status)
    Assert.Equal(Some $"/api/documents/{docB:D}/content#page=3", unassociated.ContentUrl)

    let deleted =
        QaApp.resolveCitation
            (RetrievalScope.Project projectA)
            projectDocs
            libraryDocs
            (storedCitation docC "snapshot-c.pdf" 1)

    Assert.Equal(CitationStatus.DocumentDeleted, deleted.Status)
    Assert.Equal(None, deleted.ContentUrl)
    Assert.Equal("snapshot-c.pdf", deleted.OriginalFileName)

    // Library and Document scopes never produce Unassociated.
    let libraryAvailable =
        QaApp.resolveCitation RetrievalScope.Library Set.empty libraryDocs (storedCitation docB "b.pdf" 3)

    Assert.Equal(CitationStatus.Available, libraryAvailable.Status)

    let documentAvailable =
        QaApp.resolveCitation
            (RetrievalScope.Document docA)
            Set.empty
            libraryDocs
            (storedCitation docB "b.pdf" 3)

    Assert.Equal(CitationStatus.Available, documentAvailable.Status)

[<Fact; Trait("Task", "T002")>]
let ``listEntries and findEntry resolve citations against current project and library state`` () =
    let entryId = Guid("00000000-0000-0000-0000-000000000010")

    let entry =
        storedEntry
            entryId
            (RetrievalScope.Project projectA)
            "pergunta"
            [ storedPoint
                "ponto"
                [ storedCitation docA "snapshot-a.pdf" 2
                  storedCitation docB "snapshot-b.pdf" 3
                  storedCitation docC "snapshot-c.pdf" 1 ] ]
            t1

    let _, retrievalStore = makeRetrieval (Set.ofList [ projectA ]) Set.empty Map.empty Map.empty

    let _, qaStore =
        makeQa
            [ entry ]
            (Map.ofList [ projectA, Set.ofList [ docA ] ])
            (Map.ofList [ docA, libraryDocument docA "a.pdf"; docB, libraryDocument docB "b.pdf" ])
            Set.empty

    let found = unwrap (QaApp.findEntry qaStore entryId)
    let citations = found.Points.Head.Citations

    Assert.Equal<CitationStatus list>(
        [ CitationStatus.Available; CitationStatus.Unassociated; CitationStatus.DocumentDeleted ],
        citations |> List.map (fun c -> c.Status))
    Assert.Equal<string list>(
        [ "snapshot-a.pdf"; "snapshot-b.pdf"; "snapshot-c.pdf" ],
        citations |> List.map (fun c -> c.OriginalFileName))
    Assert.Equal(None, citations[2].ContentUrl)

    let listed = unwrap (QaApp.listEntries retrievalStore qaStore None)
    Assert.Equal(CitationStatus.Unassociated, listed.Head.Points.Head.Citations[1].Status)

[<Fact; Trait("Task", "T002")>]
let ``findEntry and deleteEntry report EntryNotFound and delete only existing entries`` () =
    let entryId = Guid("00000000-0000-0000-0000-000000000020")
    let missing = Guid("00000000-0000-0000-0000-000000000099")

    let entry = storedEntry entryId RetrievalScope.Library "pergunta" [] t1
    let fake, qaStore = makeQa [ entry ] Map.empty Map.empty Set.empty

    Assert.Equal(Error QaApp.QaError.EntryNotFound, QaApp.findEntry qaStore missing)
    Assert.Equal(entryId, (unwrap (QaApp.findEntry qaStore entryId)).Id)

    Assert.Equal(Error QaApp.QaError.EntryNotFound, QaApp.deleteEntry qaStore missing)
    Assert.Empty(fake.Deleted)

    Assert.Equal(Ok (), QaApp.deleteEntry qaStore entryId)
    Assert.Equal<Guid list>([ entryId ], fake.Deleted)
    Assert.Equal(Error QaApp.QaError.EntryNotFound, QaApp.findEntry qaStore entryId)
    Assert.Equal(Error QaApp.QaError.EntryNotFound, QaApp.deleteEntry qaStore entryId)
