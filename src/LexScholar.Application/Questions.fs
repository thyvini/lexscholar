/// Application workflows for grounded questions and answers (F011):
/// multi-term local evidence preparation over F008's retrieval port,
/// strict single-call asking through F013's chat capability, and history
/// reads with citations resolved dynamically against current state.
/// Pure and storage-agnostic: callers supply capability functions only.
module LexScholar.Application.Questions

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks
open LexScholar.Domain

/// Why a Q&A operation failed.
[<RequireQualifiedAccess>]
type QaError =
    | InvalidQuestion of QuestionValidationError
    | ProjectNotFound
    | DocumentNotFound
    | EntryNotFound
    | ServiceFailure of Summarize.ServiceError
    | UnusableOutput
    | Cancelled

/// Capabilities supplied by Infrastructure, one function per storage need so
/// workflows take only what they call.
type QaStore =
    { ListEntries: RetrievalScope option -> StoredQaEntry list
      FindEntry: Guid -> StoredQaEntry option
      InsertEntry: StoredQaEntry -> unit
      DeleteEntry: Guid -> bool
      ProjectDocuments: Guid -> Set<Guid>
      LibraryDocuments: unit -> Map<Guid, LibraryDocument>
      IsPendingDeletion: Guid -> bool }

/// Evidence selected locally for one question, ready to preview or send.
type PreparedEvidence =
    { Question: QuestionText
      Scope: RetrievalScope
      ScopeDocumentFileName: string option
      Passages: EvidencePassage list
      Coverage: QaCoverageSnapshot }

[<RequireQualifiedAccess>]
type EvidencePreparation =
    | Ready of PreparedEvidence
    | NoEvidence of QaCoverageSnapshot

let private coverageSnapshot (coverage: ScopeIndexCoverage) : QaCoverageSnapshot =
    { TotalDocuments = coverage.TotalDocuments
      IndexedDocuments = coverage.IndexedDocuments
      PendingDocuments = coverage.PendingDocuments
      FailedDocuments = coverage.FailedDocuments
      UnreadablePages = coverage.UnreadablePages }

/// Verifies that a document scope still resolves: the document must exist in
/// the retrieval store and must not be pending deletion.
let private verifyScope
    (retrievalStore: Retrieval.Store)
    (qaStore: QaStore)
    (scope: RetrievalScope)
    : Result<unit, QaError> =
    match scope with
    | RetrievalScope.Library -> Ok ()
    | RetrievalScope.Project projectId ->
        if retrievalStore.ProjectExists projectId then
            Ok ()
        else
            Error QaError.ProjectNotFound
    | RetrievalScope.Document documentId ->
        if retrievalStore.DocumentExists documentId && not (qaStore.IsPendingDeletion documentId) then
            Ok ()
        else
            Error QaError.DocumentNotFound

let private scopeDocumentFileName
    (libraryDocuments: Map<Guid, LibraryDocument>)
    (scope: RetrievalScope)
    : string option =
    match scope with
    | RetrievalScope.Document documentId ->
        libraryDocuments
        |> Map.tryFind documentId
        |> Option.map (fun document -> document.OriginalFileName)
    | _ -> None

/// One merged retrieval hit with the set of term indices that matched it and
/// the best (lowest) rank position it achieved in any single search.
type private MergedHit =
    { Hit: RetrievedPassage
      MatchedTerms: Set<int>
      BestRank: int }

let private mergeHits
    (qaStore: QaStore)
    (andTermCount: int)
    (andHits: RetrievedPassage list)
    (individualHits: (int * RetrievedPassage list) list)
    : (Guid * int) list =
    let merged = Dictionary<Guid * int, MergedHit>()

    let addHit (key: Guid * int) (hit: RetrievedPassage) (termIndices: int list) (rank: int) =
        match merged.TryGetValue(key) with
        | true, existing ->
            merged.[key] <-
                { existing with
                    MatchedTerms = Set.union existing.MatchedTerms (Set.ofList termIndices)
                    BestRank = min existing.BestRank rank }
        | _ ->
            merged.[key] <-
                { Hit = hit
                  MatchedTerms = Set.ofList termIndices
                  BestRank = rank }

    // An AND hit matched every AND term by construction.
    andHits
    |> List.iteri (fun rank hit ->
        if not (qaStore.IsPendingDeletion hit.DocumentId) then
            addHit (hit.DocumentId, hit.PageNumber) hit [ 0 .. andTermCount - 1 ] rank
        else
            ())

    individualHits
    |> List.iter (fun (termIndex, hits) ->
        hits
        |> List.iteri (fun rank hit ->
            if not (qaStore.IsPendingDeletion hit.DocumentId) then
                addHit (hit.DocumentId, hit.PageNumber) hit [ termIndex ] rank
            else
                ()))

    merged.Values
    |> Seq.toList
    |> List.sortWith (fun a b ->
        let byMatched = compare b.MatchedTerms.Count a.MatchedTerms.Count
        if byMatched <> 0 then
            byMatched
        else
            let byRank = compare a.BestRank b.BestRank
            if byRank <> 0 then
                byRank
            else
                let byDocument = compare a.Hit.DocumentId b.Hit.DocumentId
                if byDocument <> 0 then
                    byDocument
                else
                    compare a.Hit.PageNumber b.Hit.PageNumber)
    |> List.map (fun mergedHit -> (mergedHit.Hit.DocumentId, mergedHit.Hit.PageNumber))

/// Search failures (for example an AND query exceeding the F008 query bound)
/// degrade to no hits for that attempt: the per-term fallback or the
/// `NoEvidence` short-circuit then decides the outcome.
let private hitsOf (result: Result<RetrievalPage, RetrievalError>) : RetrievedPassage list =
    match result with
    | Ok page -> page.Hits
    | Error _ -> []

/// Prepares locally retrieved evidence for a question. Validates the
/// question, verifies the scope, snapshots coverage, then searches with an
/// AND query over up to six extracted terms and — when fewer than
/// `EvidenceSelection.maximumPassages` hits come back for a multi-term
/// question — per-term searches merged deterministically, excluding
/// pending-deletion documents throughout. Zero terms or zero selected
/// passages yield `NoEvidence` so the caller can short-circuit with no
/// outbound AI call.
let prepareEvidence
    (retrievalStore: Retrieval.Store)
    (qaStore: QaStore)
    (scope: RetrievalScope)
    (rawQuestion: string)
    : Result<EvidencePreparation, QaError> =
    match QuestionText.create rawQuestion with
    | Error err -> Error (QaError.InvalidQuestion err)
    | Ok question ->
        match verifyScope retrievalStore qaStore scope with
        | Error err -> Error err
        | Ok () ->
            let coverage = coverageSnapshot (retrievalStore.GetScopeCoverage scope)
            let terms = QuestionQuery.extractTerms question.Value

            if terms.IsEmpty then
                Ok (EvidencePreparation.NoEvidence coverage)
            else
                let libraryDocuments = qaStore.LibraryDocuments()

                let andTerms = List.take (min 6 terms.Length) terms
                let andQuery = String.concat " " andTerms

                let andHits =
                    andQuery
                    |> fun query ->
                        Retrieval.search
                            retrievalStore
                            scope
                            query
                            (Some EvidenceSelection.maximumPassages)
                            (Some 0)
                    |> hitsOf

                let individualHits =
                    if andHits.Length < EvidenceSelection.maximumPassages && terms.Length > 1 then
                        terms
                        |> List.indexed
                        |> List.map (fun (termIndex, term) ->
                            let hits =
                                Retrieval.search
                                    retrievalStore
                                    scope
                                    term
                                    (Some EvidenceSelection.maximumPassages)
                                    (Some 0)
                                |> hitsOf

                            termIndex, hits)
                    else
                        []

                let rankedRefs = mergeHits qaStore andTerms.Length andHits individualHits

                let rankOf =
                    rankedRefs |> List.indexed |> List.map (fun (rank, r) -> r, rank) |> Map.ofList

                let candidates : EvidencePassage list =
                    rankedRefs
                    |> Retrieval.loadPassages retrievalStore
                    |> List.filter (fun page -> not (qaStore.IsPendingDeletion page.DocumentId))
                    // Re-apply the merged ranking in case a store returns page
                    // texts in a different order than requested.
                    |> List.sortBy (fun page ->
                        rankOf
                        |> Map.tryFind (page.DocumentId, page.PageNumber)
                        |> Option.defaultValue Int32.MaxValue)
                    |> List.map (fun page ->
                        { DocumentId = page.DocumentId
                          OriginalFileName =
                            libraryDocuments
                            |> Map.tryFind page.DocumentId
                            |> Option.map (fun d -> d.OriginalFileName)
                            |> Option.defaultValue page.OriginalFileName
                          PageNumber = page.PageNumber
                          Text = page.Text })

                let selected = EvidenceSelection.selectPassages candidates

                if selected.IsEmpty then
                    Ok (EvidencePreparation.NoEvidence coverage)
                else
                    Ok
                        (EvidencePreparation.Ready
                            { Question = question
                              Scope = scope
                              ScopeDocumentFileName = scopeDocumentFileName libraryDocuments scope
                              Passages = selected
                              Coverage = coverage })

/// Cloud-confirmation parity check: `approved` must be the exact set of
/// passages in `prepared` — non-empty, within the selection bound, with no
/// duplicates. Returns the prepared passages (in prepared order) on an exact
/// match, otherwise `None` so the caller can answer `409
/// confirmation_required` with a fresh preview.
let verifyApprovedPassages (prepared: PreparedEvidence) (approved: (Guid * int) list) : EvidencePassage list option =
    let preparedSet =
        prepared.Passages |> List.map (fun p -> (p.DocumentId, p.PageNumber)) |> Set.ofList

    if
        approved.IsEmpty
        || approved.Length > EvidenceSelection.maximumPassages
        || (approved |> List.distinct).Length <> approved.Length
        || Set.ofList approved <> preparedSet
    then
        None
    else
        Some prepared.Passages

/// Everything the ask workflow needs from the configured service. The
/// completion capability is the same shape as `Summarize.Capabilities`.
type AskContext =
    { ProviderLabel: string
      ServiceHost: string
      Model: string
      Complete: Summarize.ChatMessage list -> CancellationToken -> Task<Result<string, Summarize.ServiceError>>
      NewId: unit -> Guid
      Now: unit -> DateTimeOffset }

/// Resolves one stored citation against current library/project state.
/// Missing from the library -> `DocumentDeleted` (no URL); project-scoped
/// but no longer associated with the project -> `Unassociated` (still
/// clickable); otherwise `Available`.
let resolveCitation
    (scope: RetrievalScope)
    (projectDocs: Set<Guid>)
    (libraryDocs: Map<Guid, LibraryDocument>)
    (citation: StoredAnswerCitation)
    : ResolvedAnswerCitation =
    let status =
        if not (libraryDocs.ContainsKey citation.DocumentId) then
            CitationStatus.DocumentDeleted
        else
            match scope with
            | RetrievalScope.Project _
                when not (projectDocs.Contains citation.DocumentId) ->
                CitationStatus.Unassociated
            | _ -> CitationStatus.Available

    { DocumentId = citation.DocumentId
      OriginalFileName = citation.OriginalFileName
      PageNumber = citation.PageNumber
      Status = status
      ContentUrl = QaCitation.contentUrl citation.DocumentId citation.PageNumber status }

let private projectDocumentsOf (qaStore: QaStore) (scope: RetrievalScope) : Set<Guid> =
    match scope with
    | RetrievalScope.Project projectId -> qaStore.ProjectDocuments projectId
    | _ -> Set.empty

let private resolveWith
    (qaStore: QaStore)
    (libraryDocs: Map<Guid, LibraryDocument>)
    (stored: StoredQaEntry)
    : ResolvedQaEntry =
    let projectDocs = projectDocumentsOf qaStore stored.Scope

    { Id = stored.Id
      Scope = stored.Scope
      ScopeDocumentFileName = stored.ScopeDocumentFileName
      Question = stored.Question
      InsufficientEvidence = stored.InsufficientEvidence
      Points =
        stored.Points
        |> List.map (fun point ->
            { Text = point.Text
              Citations =
                point.Citations
                |> List.map (resolveCitation stored.Scope projectDocs libraryDocs) })
      DroppedCitationsCount = stored.DroppedCitationsCount
      Coverage = stored.Coverage
      Provenance = stored.Provenance
      CreatedUtc = stored.CreatedUtc }

/// Resolves a stored entry against current document state.
let resolveEntry (qaStore: QaStore) (stored: StoredQaEntry) : ResolvedQaEntry =
    resolveWith qaStore (qaStore.LibraryDocuments()) stored

let private completeSafely
    (ctx: AskContext)
    (messages: Summarize.ChatMessage list)
    (cancellation: CancellationToken)
    : Task<Result<Result<string, Summarize.ServiceError>, QaError>> =
    task {
        try
            let! result = ctx.Complete messages cancellation
            return Ok result
        with :? OperationCanceledException ->
            return Error QaError.Cancelled
    }

/// Asks the configured service one grounded question over prepared evidence,
/// strictly verifies the returned citations against the supplied passages,
/// and persists the entry — never after cancellation. `Summarize.ServiceError`
/// has no `Cancelled` case in this codebase, so cancellation is detected via
/// the token (before and after the call, and again before persisting) and via
/// `OperationCanceledException` from the completion capability; every other
/// service error maps to `ServiceFailure`.
let ask
    (qaStore: QaStore)
    (ctx: AskContext)
    (prepared: PreparedEvidence)
    (cancellation: CancellationToken)
    : Task<Result<ResolvedQaEntry, QaError>> =
    task {
        let messages =
            QaPrompt.buildMessages prepared.Question prepared.Passages
            |> List.map (fun (role, content) -> { Role = role; Content = content } : Summarize.ChatMessage)

        let! completion =
            if cancellation.IsCancellationRequested then
                Task.FromResult(Error QaError.Cancelled)
            else
                completeSafely ctx messages cancellation

        return
            match completion with
            | Error cancelled -> Error cancelled
            | Ok _ when cancellation.IsCancellationRequested -> Error QaError.Cancelled
            | Ok (Error err) -> Error (QaError.ServiceFailure err)
            | Ok (Ok rawOutput) ->
                match QaResponseParser.parse prepared.Passages rawOutput with
                | Error _ -> Error QaError.UnusableOutput
                | Ok parsed when cancellation.IsCancellationRequested -> Error QaError.Cancelled
                | Ok parsed ->
                    let stored: StoredQaEntry =
                        { Id = ctx.NewId()
                          Scope = prepared.Scope
                          ScopeDocumentFileName = prepared.ScopeDocumentFileName
                          Question = prepared.Question.Value
                          InsufficientEvidence = parsed.InsufficientEvidence
                          Points = parsed.Points
                          DroppedCitationsCount = parsed.DroppedCitationsCount
                          Coverage = prepared.Coverage
                          Provenance =
                            { ProviderLabel = ctx.ProviderLabel
                              ServiceHost = ctx.ServiceHost
                              Model = ctx.Model
                              InspectedPassageCount = prepared.Passages.Length
                              InspectedDocumentCount =
                                prepared.Passages
                                |> List.map (fun p -> p.DocumentId)
                                |> List.distinct
                                |> List.length }
                          CreatedUtc = ctx.Now() }

                    qaStore.InsertEntry stored
                    Ok (resolveEntry qaStore stored)
    }

/// Q&A history entries, optionally filtered by scope, ordered by
/// `CreatedUtc` descending then `Id` ascending, with citations resolved
/// dynamically against current document state.
let listEntries
    (retrievalStore: Retrieval.Store)
    (qaStore: QaStore)
    (scopeFilter: RetrievalScope option)
    : Result<ResolvedQaEntry list, QaError> =
    let verified =
        match scopeFilter with
        | None -> Ok ()
        | Some scope -> verifyScope retrievalStore qaStore scope

    match verified with
    | Error err -> Error err
    | Ok () ->
        let libraryDocuments = qaStore.LibraryDocuments()

        qaStore.ListEntries scopeFilter
        |> List.filter (fun entry ->
            match scopeFilter with
            | None -> true
            | Some scope -> entry.Scope = scope)
        |> List.sortWith (fun a b ->
            let byCreated = compare b.CreatedUtc a.CreatedUtc
            if byCreated <> 0 then byCreated else compare a.Id b.Id)
        |> List.map (resolveWith qaStore libraryDocuments)
        |> Ok

/// One Q&A entry with citations resolved against current document state.
let findEntry (qaStore: QaStore) (entryId: Guid) : Result<ResolvedQaEntry, QaError> =
    match qaStore.FindEntry entryId with
    | Some stored -> Ok (resolveEntry qaStore stored)
    | None -> Error QaError.EntryNotFound

/// Deletes one Q&A entry; touches nothing else.
let deleteEntry (qaStore: QaStore) (entryId: Guid) : Result<unit, QaError> =
    if qaStore.DeleteEntry entryId then
        Ok ()
    else
        Error QaError.EntryNotFound
