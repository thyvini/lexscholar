/// Application workflows and F011-ready retrieval port for local PDF search (F008).
namespace LexScholar.Application

open System
open LexScholar.Domain

/// Why a retrieval query or status lookup failed.
[<RequireQualifiedAccess>]
type RetrievalError =
    | InvalidQuery of QueryError
    | InvalidPagination
    | ProjectNotFound
    | DocumentNotFound

module Retrieval =
    [<Literal>]
    let defaultLimit = 20

    [<Literal>]
    let minimumLimit = 1

    [<Literal>]
    let maximumLimit = 100

    [<Literal>]
    let defaultOffset = 0

    [<Literal>]
    let maximumOffset = 10_000

    /// Capabilities supplied by Infrastructure. Reused directly by F011 grounded Q&A.
    type Store =
        { ProjectExists: Guid -> bool
          DocumentExists: Guid -> bool
          Search: RetrievalScope -> ParsedQuery -> int -> int -> RetrievalPage
          GetDocumentIndex: Guid -> DocumentIndexInfo option
          GetScopeCoverage: RetrievalScope -> ScopeIndexCoverage
          GetPageTexts: (Guid * int) list -> IndexedPageContent list }

    let private verifyScope (store: Store) (scope: RetrievalScope) : Result<unit, RetrievalError> =
        match scope with
        | RetrievalScope.Library -> Ok ()
        | RetrievalScope.Project projectId ->
            if store.ProjectExists projectId then
                Ok ()
            else
                Error RetrievalError.ProjectNotFound
        | RetrievalScope.Document documentId ->
            if store.DocumentExists documentId then
                Ok ()
            else
                Error RetrievalError.DocumentNotFound

    let search
        (store: Store)
        (scope: RetrievalScope)
        (rawQuery: string)
        (limit: int option)
        (offset: int option)
        : Result<RetrievalPage, RetrievalError> =
        match RetrievalQuery.parse rawQuery with
        | Error err -> Error (RetrievalError.InvalidQuery err)
        | Ok parsed ->
            let resolvedLimit = defaultArg limit defaultLimit
            let resolvedOffset = defaultArg offset defaultOffset
            if
                resolvedLimit < minimumLimit
                || resolvedLimit > maximumLimit
                || resolvedOffset < 0
                || resolvedOffset > maximumOffset
            then
                Error RetrievalError.InvalidPagination
            else
                match verifyScope store scope with
                | Error err -> Error err
                | Ok () -> Ok (store.Search scope parsed resolvedLimit resolvedOffset)

    let documentIndex (store: Store) (documentId: Guid) : Result<DocumentIndexInfo, RetrievalError> =
        match store.GetDocumentIndex documentId with
        | Some info -> Ok info
        | None -> Error RetrievalError.DocumentNotFound

    let scopeCoverage (store: Store) (scope: RetrievalScope) : Result<ScopeIndexCoverage, RetrievalError> =
        match verifyScope store scope with
        | Error err -> Error err
        | Ok () -> Ok (store.GetScopeCoverage scope)

    let loadPassages (store: Store) (references: (Guid * int) list) : IndexedPageContent list =
        let deduped =
            references
            |> List.filter (fun (docId, pageNumber) -> docId <> Guid.Empty && pageNumber >= 1)
            |> List.distinct
        if deduped.IsEmpty then
            []
        else
            store.GetPageTexts deduped
