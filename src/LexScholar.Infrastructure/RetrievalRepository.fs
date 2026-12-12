/// SQLite FTS5 local retrieval repository and F011 grounding store (F008).
module LexScholar.Infrastructure.RetrievalRepository

open System
open System.Globalization
open System.Linq
open System.Text
open Microsoft.Data.Sqlite
open Microsoft.EntityFrameworkCore
open LexScholar.Application
open LexScholar.Domain

[<Literal>]
let currentIndexVersion = 1

let private matchStart = '\u001E'
let private matchEnd = '\u001F'

let private isReadableText (text: string) =
    not (String.IsNullOrEmpty text) && (text |> Seq.exists Char.IsLetterOrDigit)

let private cleanStoredText (text: string) =
    if String.IsNullOrEmpty text then
        ""
    else
        text.Replace(string matchStart, "").Replace(string matchEnd, "")

let private sanitizeErrorCode (code: string) =
    if code = IndexErrorCode.documentUnavailable then
        IndexErrorCode.documentUnavailable
    else
        IndexErrorCode.extractionFailed

let private parseTimestamp (value: string) =
    DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)

let private isPendingDb (db: WorkspaceDb) (documentId: Guid) =
    db.Set<DeletionItemRow>().AsNoTracking().Any(fun row -> row.DocumentId = documentId && row.Status <> "deleted")

/// Splits an FTS5 snippet marked with ASCII RS/US control markers into plain-text segments (zero raw HTML).
let parseSnippet (raw: string) : SnippetSegment list =
    if String.IsNullOrEmpty raw then
        []
    else
        let segments = ResizeArray<SnippetSegment>()
        let buffer = StringBuilder()
        let mutable inMatch = false
        let flush () =
            if buffer.Length > 0 then
                segments.Add { Text = buffer.ToString(); IsMatch = inMatch }
                buffer.Clear() |> ignore
        for c in raw do
            if c = matchStart then
                flush ()
                inMatch <- true
            elif c = matchEnd then
                flush ()
                inMatch <- false
            else
                buffer.Append(c) |> ignore
        flush ()
        Seq.toList segments

let markPending (coordination: LibraryCoordination) (dataDirectory: string) (documentId: Guid) : unit =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory
        use transaction = db.Database.BeginTransaction()
        let docExists = db.Set<LibraryDocumentRow>().AsNoTracking().Any(fun row -> row.Id = documentId)
        if docExists && not (isPendingDb db documentId) then
            // A pending document has no searchable pages: drop the previous index
            // so search and F011 grounding can never serve stale text.
            db.Set<DocumentPageRow>().Where(fun row -> row.DocumentId = documentId).ExecuteDelete() |> ignore
            let now = DateTimeOffset.UtcNow
            let existing = db.Set<DocumentIndexStateRow>().Find(documentId)
            if isNull (box existing) then
                db.Add(
                    DocumentIndexStateRow(
                        DocumentId = documentId,
                        Status = "pending",
                        IndexedPageCount = 0,
                        ReadablePageCount = 0,
                        UnreadablePageCount = 0,
                        IndexVersion = currentIndexVersion,
                        UpdatedUtc = now,
                        ErrorCode = null))
                |> ignore
            else
                existing.Status <- "pending"
                existing.IndexedPageCount <- 0
                existing.ReadablePageCount <- 0
                existing.UnreadablePageCount <- 0
                existing.IndexVersion <- currentIndexVersion
                existing.UpdatedUtc <- now
                existing.ErrorCode <- null
            db.SaveChanges() |> ignore
            transaction.Commit())

let saveIndexedPages (coordination: LibraryCoordination) (dataDirectory: string) (documentId: Guid) (pages: PageText list) : unit =
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory
        use transaction = db.Database.BeginTransaction()
        let docExists = db.Set<LibraryDocumentRow>().AsNoTracking().Any(fun row -> row.Id = documentId)
        if docExists && not (isPendingDb db documentId) then
            let orderedPages =
                pages
                |> List.filter (fun p -> p.Number >= 1)
                |> List.distinctBy _.Number
                |> List.sortBy _.Number

            db.Set<DocumentPageRow>().Where(fun row -> row.DocumentId = documentId).ExecuteDelete() |> ignore

            let mutable readableCount = 0
            let mutable unreadableCount = 0
            for page in orderedPages do
                let cleaned = cleanStoredText page.Text
                if isReadableText cleaned then
                    readableCount <- readableCount + 1
                    db.Add(
                        DocumentPageRow(
                            DocumentId = documentId,
                            PageNumber = page.Number,
                            IsReadable = 1,
                            CharCount = cleaned.Length,
                            Text = cleaned))
                    |> ignore
                else
                    unreadableCount <- unreadableCount + 1
                    db.Add(
                        DocumentPageRow(
                            DocumentId = documentId,
                            PageNumber = page.Number,
                            IsReadable = 0,
                            CharCount = 0,
                            Text = ""))
                    |> ignore

            let indexedCount = readableCount + unreadableCount
            let now = DateTimeOffset.UtcNow
            let existing = db.Set<DocumentIndexStateRow>().Find(documentId)
            if isNull (box existing) then
                db.Add(
                    DocumentIndexStateRow(
                        DocumentId = documentId,
                        Status = "indexed",
                        IndexedPageCount = indexedCount,
                        ReadablePageCount = readableCount,
                        UnreadablePageCount = unreadableCount,
                        IndexVersion = currentIndexVersion,
                        UpdatedUtc = now,
                        ErrorCode = null))
                |> ignore
            else
                existing.Status <- "indexed"
                existing.IndexedPageCount <- indexedCount
                existing.ReadablePageCount <- readableCount
                existing.UnreadablePageCount <- unreadableCount
                existing.IndexVersion <- currentIndexVersion
                existing.UpdatedUtc <- now
                existing.ErrorCode <- null

            db.SaveChanges() |> ignore
            transaction.Commit())

let markFailed (coordination: LibraryCoordination) (dataDirectory: string) (documentId: Guid) (errorCode: string) : unit =
    let sanitized = sanitizeErrorCode errorCode
    coordination.Mutation(fun () ->
        use db = WorkspaceDb.create dataDirectory
        use transaction = db.Database.BeginTransaction()
        let docExists = db.Set<LibraryDocumentRow>().AsNoTracking().Any(fun row -> row.Id = documentId)
        if docExists && not (isPendingDb db documentId) then
            db.Set<DocumentPageRow>().Where(fun row -> row.DocumentId = documentId).ExecuteDelete() |> ignore
            let now = DateTimeOffset.UtcNow
            let existing = db.Set<DocumentIndexStateRow>().Find(documentId)
            if isNull (box existing) then
                db.Add(
                    DocumentIndexStateRow(
                        DocumentId = documentId,
                        Status = "failed",
                        IndexedPageCount = 0,
                        ReadablePageCount = 0,
                        UnreadablePageCount = 0,
                        IndexVersion = currentIndexVersion,
                        UpdatedUtc = now,
                        ErrorCode = sanitized))
                |> ignore
            else
                existing.Status <- "failed"
                existing.IndexedPageCount <- 0
                existing.ReadablePageCount <- 0
                existing.UnreadablePageCount <- 0
                existing.IndexVersion <- currentIndexVersion
                existing.UpdatedUtc <- now
                existing.ErrorCode <- sanitized
            db.SaveChanges() |> ignore
            transaction.Commit())

let private openReadConnection (dataDirectory: string) =
    let connection = new SqliteConnection(WorkspaceDb.connectionString dataDirectory)
    connection.Open()
    connection

let listPendingOrMissing (dataDirectory: string) : Guid list =
    use connection = openReadConnection dataDirectory
    use command = connection.CreateCommand()
    command.CommandText <-
        """
        SELECT d.Id
        FROM LibraryDocuments d
        LEFT JOIN DocumentIndexStates s ON s.DocumentId = d.Id
        WHERE NOT EXISTS (
            SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
        )
          AND (s.DocumentId IS NULL OR s.Status = 'pending' OR s.IndexVersion < @version)
        ORDER BY d.ImportedUtc ASC, d.Id ASC
        """
    command.Parameters.AddWithValue("@version", currentIndexVersion) |> ignore
    use reader = command.ExecuteReader()
    let ids = ResizeArray<Guid>()
    while reader.Read() do
        ids.Add(Guid.Parse(reader.GetString(0)))
    Seq.toList ids

let listReindexable (dataDirectory: string) (documentId: Guid option) : Guid list =
    use connection = openReadConnection dataDirectory
    use command = connection.CreateCommand()
    match documentId with
    | Some id ->
        command.CommandText <-
            """
            SELECT d.Id
            FROM LibraryDocuments d
            WHERE d.Id = @docId
              AND NOT EXISTS (
                  SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
              )
            """
        command.Parameters.AddWithValue("@docId", id.ToString("D")) |> ignore
    | None ->
        command.CommandText <-
            """
            SELECT d.Id
            FROM LibraryDocuments d
            LEFT JOIN DocumentIndexStates s ON s.DocumentId = d.Id
            WHERE NOT EXISTS (
                SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
            )
              AND (s.DocumentId IS NULL OR s.Status IN ('pending', 'failed') OR s.IndexVersion < @version)
            ORDER BY d.ImportedUtc ASC, d.Id ASC
            """
        command.Parameters.AddWithValue("@version", currentIndexVersion) |> ignore
    use reader = command.ExecuteReader()
    let ids = ResizeArray<Guid>()
    while reader.Read() do
        ids.Add(Guid.Parse(reader.GetString(0)))
    Seq.toList ids

let private scopeFragments (scope: RetrievalScope) =
    match scope with
    | RetrievalScope.Library -> "", "", None
    | RetrievalScope.Project projectId ->
        "JOIN ProjectDocuments pd ON pd.DocumentId = d.Id", "AND pd.ProjectId = @scopeId", Some (projectId.ToString("D"))
    | RetrievalScope.Document documentId ->
        "", "AND d.Id = @scopeId", Some (documentId.ToString("D"))

let private getScopeCoverageWithTransaction (connection: SqliteConnection) (transaction: SqliteTransaction) (scope: RetrievalScope) : ScopeIndexCoverage =
    let projectJoin, scopeWhere, scopeParam = scopeFragments scope
    use command = connection.CreateCommand()
    command.Transaction <- transaction
    command.CommandText <-
        $"""
        SELECT
            COUNT(*) AS TotalDocuments,
            COALESCE(SUM(CASE WHEN s.Status = 'indexed' THEN 1 ELSE 0 END), 0) AS IndexedDocuments,
            COALESCE(SUM(CASE WHEN s.Status IS NULL OR s.Status = 'pending' THEN 1 ELSE 0 END), 0) AS PendingDocuments,
            COALESCE(SUM(CASE WHEN s.Status = 'failed' THEN 1 ELSE 0 END), 0) AS FailedDocuments,
            COALESCE(SUM(CASE WHEN s.Status = 'indexed' THEN s.UnreadablePageCount ELSE 0 END), 0) AS UnreadablePages,
            COALESCE(SUM(CASE WHEN s.Status = 'indexed' AND s.UnreadablePageCount > 0 THEN 1 ELSE 0 END), 0) AS DocumentsWithUnreadablePages,
            COALESCE(SUM(CASE WHEN s.Status = 'indexed' AND s.IndexedPageCount > 0 AND s.ReadablePageCount = 0 THEN 1 ELSE 0 END), 0) AS FullyUnreadableDocuments
        FROM LibraryDocuments d
        {projectJoin}
        LEFT JOIN DocumentIndexStates s ON s.DocumentId = d.Id
        WHERE NOT EXISTS (
            SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
        )
        {scopeWhere}
        """
    match scopeParam with
    | Some id -> command.Parameters.AddWithValue("@scopeId", id) |> ignore
    | None -> ()
    use reader = command.ExecuteReader()
    if reader.Read() then
        { TotalDocuments = reader.GetInt32(0)
          IndexedDocuments = reader.GetInt32(1)
          PendingDocuments = reader.GetInt32(2)
          FailedDocuments = reader.GetInt32(3)
          UnreadablePages = reader.GetInt32(4)
          DocumentsWithUnreadablePages = reader.GetInt32(5)
          FullyUnreadableDocuments = reader.GetInt32(6) }
    else
        { TotalDocuments = 0
          IndexedDocuments = 0
          PendingDocuments = 0
          FailedDocuments = 0
          UnreadablePages = 0
          DocumentsWithUnreadablePages = 0
          FullyUnreadableDocuments = 0 }

let getScopeCoverage (dataDirectory: string) (scope: RetrievalScope) : ScopeIndexCoverage =
    use connection = openReadConnection dataDirectory
    use transaction = connection.BeginTransaction()
    getScopeCoverageWithTransaction connection transaction scope

let search (dataDirectory: string) (scope: RetrievalScope) (query: ParsedQuery) (limit: int) (offset: int) : RetrievalPage =
    use connection = openReadConnection dataDirectory
    use transaction = connection.BeginTransaction()
    let projectJoin, scopeWhere, scopeParam = scopeFragments scope

    let totalHits =
        use countCmd = connection.CreateCommand()
        countCmd.Transaction <- transaction
        countCmd.CommandText <-
            $"""
            SELECT COUNT(*)
            FROM DocumentPagesFts
            JOIN DocumentPages p ON p.Id = DocumentPagesFts.rowid
            JOIN LibraryDocuments d ON d.Id = p.DocumentId
            {projectJoin}
            WHERE DocumentPagesFts MATCH @match
              AND p.IsReadable = 1
              {scopeWhere}
              AND NOT EXISTS (
                  SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
              )
            """
        countCmd.Parameters.AddWithValue("@match", query.FtsExpression) |> ignore
        match scopeParam with
        | Some id -> countCmd.Parameters.AddWithValue("@scopeId", id) |> ignore
        | None -> ()
        Convert.ToInt32(countCmd.ExecuteScalar())

    let hits = ResizeArray<RetrievedPassage>()
    if totalHits > 0 && offset < totalHits then
        use hitsCmd = connection.CreateCommand()
        hitsCmd.Transaction <- transaction
        hitsCmd.CommandText <-
            $"""
            SELECT
                d.Id,
                d.OriginalFileName,
                d.PageCount,
                p.PageNumber,
                bm25(DocumentPagesFts) AS Score,
                snippet(DocumentPagesFts, 0, char(30), char(31), '…', 24) AS Snippet
            FROM DocumentPagesFts
            JOIN DocumentPages p ON p.Id = DocumentPagesFts.rowid
            JOIN LibraryDocuments d ON d.Id = p.DocumentId
            {projectJoin}
            WHERE DocumentPagesFts MATCH @match
              AND p.IsReadable = 1
              {scopeWhere}
              AND NOT EXISTS (
                  SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
              )
            ORDER BY bm25(DocumentPagesFts) ASC, d.Id ASC, p.PageNumber ASC
            LIMIT @limit OFFSET @offset
            """
        hitsCmd.Parameters.AddWithValue("@match", query.FtsExpression) |> ignore
        hitsCmd.Parameters.AddWithValue("@limit", limit) |> ignore
        hitsCmd.Parameters.AddWithValue("@offset", offset) |> ignore
        match scopeParam with
        | Some id -> hitsCmd.Parameters.AddWithValue("@scopeId", id) |> ignore
        | None -> ()
        use reader = hitsCmd.ExecuteReader()
        while reader.Read() do
            let rawSnippet = if reader.IsDBNull(5) then "" else reader.GetString(5)
            hits.Add
                { DocumentId = Guid.Parse(reader.GetString(0))
                  OriginalFileName = reader.GetString(1)
                  PageCount = reader.GetInt32(2)
                  PageNumber = reader.GetInt32(3)
                  Score = reader.GetDouble(4)
                  Snippet = parseSnippet rawSnippet }

    let coverage = getScopeCoverageWithTransaction connection transaction scope
    { Hits = Seq.toList hits
      TotalHits = totalHits
      Limit = limit
      Offset = offset
      Coverage = coverage }

let getDocumentIndex (dataDirectory: string) (documentId: Guid) : DocumentIndexInfo option =
    use connection = openReadConnection dataDirectory
    use transaction = connection.BeginTransaction()
    use cmd = connection.CreateCommand()
    cmd.Transaction <- transaction
    cmd.CommandText <-
        """
        SELECT
            d.PageCount,
            s.Status,
            s.IndexedPageCount,
            s.ReadablePageCount,
            s.UnreadablePageCount,
            s.UpdatedUtc,
            s.ErrorCode
        FROM LibraryDocuments d
        LEFT JOIN DocumentIndexStates s ON s.DocumentId = d.Id
        WHERE d.Id = @docId
          AND NOT EXISTS (
              SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
          )
        """
    cmd.Parameters.AddWithValue("@docId", documentId.ToString("D")) |> ignore
    use reader = cmd.ExecuteReader()
    if not (reader.Read()) then
        None
    else
        let totalPages = reader.GetInt32(0)
        if reader.IsDBNull(1) then
            Some
                { DocumentId = documentId
                  Status = IndexStatus.Pending
                  TotalPages = totalPages
                  IndexedPages = 0
                  ReadablePages = 0
                  UnreadablePages = 0
                  UnreadablePageNumbers = []
                  UpdatedUtc = None }
        else
            let statusText = reader.GetString(1)
            let indexedPages = reader.GetInt32(2)
            let readablePages = reader.GetInt32(3)
            let unreadablePages = reader.GetInt32(4)
            let updatedUtc = Some (parseTimestamp (reader.GetString(5)))
            let errorCode = if reader.IsDBNull(6) then IndexErrorCode.extractionFailed else reader.GetString(6)
            reader.Close()

            let status =
                match statusText with
                | "indexed" -> IndexStatus.Indexed
                | "failed" -> IndexStatus.Failed errorCode
                | _ -> IndexStatus.Pending

            let unreadablePageNumbers =
                if status = IndexStatus.Indexed && unreadablePages > 0 then
                    use pageCmd = connection.CreateCommand()
                    pageCmd.Transaction <- transaction
                    pageCmd.CommandText <-
                        """
                        SELECT PageNumber
                        FROM DocumentPages
                        WHERE DocumentId = @docId AND IsReadable = 0
                        ORDER BY PageNumber ASC
                        """
                    pageCmd.Parameters.AddWithValue("@docId", documentId.ToString("D")) |> ignore
                    use pageReader = pageCmd.ExecuteReader()
                    let nums = ResizeArray<int>()
                    while pageReader.Read() do
                        nums.Add(pageReader.GetInt32(0))
                    Seq.toList nums
                else
                    []

            Some
                { DocumentId = documentId
                  Status = status
                  TotalPages = totalPages
                  IndexedPages = indexedPages
                  ReadablePages = readablePages
                  UnreadablePages = unreadablePages
                  UnreadablePageNumbers = unreadablePageNumbers
                  UpdatedUtc = updatedUtc }

let getPageTexts (dataDirectory: string) (references: (Guid * int) list) : IndexedPageContent list =
    if references.IsEmpty then
        []
    else
        use connection = openReadConnection dataDirectory
        use transaction = connection.BeginTransaction()
        use cmd = connection.CreateCommand()
        cmd.Transaction <- transaction
        cmd.CommandText <-
            """
            SELECT d.OriginalFileName, p.Text
            FROM DocumentPages p
            JOIN LibraryDocuments d ON d.Id = p.DocumentId
            WHERE p.DocumentId = @docId
              AND p.PageNumber = @pageNumber
              AND p.IsReadable = 1
              AND NOT EXISTS (
                  SELECT 1 FROM DeletionItems di WHERE di.DocumentId = d.Id AND di.Status <> 'deleted'
              )
            """
        let docParam = cmd.Parameters.Add("@docId", SqliteType.Text)
        let pageParam = cmd.Parameters.Add("@pageNumber", SqliteType.Integer)
        cmd.Prepare()

        let results = ResizeArray<IndexedPageContent>()
        for (docId, pageNumber) in references do
            docParam.Value <- docId.ToString("D")
            pageParam.Value <- pageNumber
            use reader = cmd.ExecuteReader()
            if reader.Read() then
                results.Add
                    { DocumentId = docId
                      OriginalFileName = reader.GetString(0)
                      PageNumber = pageNumber
                      Text = reader.GetString(1) }
        Seq.toList results

let private projectExists (dataDirectory: string) (projectId: Guid) =
    use db = WorkspaceDb.create dataDirectory
    db.Set<ResearchProjectRow>().AsNoTracking().Any(fun row -> row.Id = projectId)

let private documentExists (dataDirectory: string) (documentId: Guid) =
    use db = WorkspaceDb.create dataDirectory
    db.Set<LibraryDocumentRow>().AsNoTracking().Any(fun row -> row.Id = documentId)
    && not (isPendingDb db documentId)

let storeFor (dataDirectory: string) : Retrieval.Store =
    { ProjectExists = projectExists dataDirectory
      DocumentExists = documentExists dataDirectory
      Search = search dataDirectory
      GetDocumentIndex = getDocumentIndex dataDirectory
      GetScopeCoverage = getScopeCoverage dataDirectory
      GetPageTexts = getPageTexts dataDirectory }
