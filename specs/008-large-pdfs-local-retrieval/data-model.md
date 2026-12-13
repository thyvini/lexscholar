# Data Model: Large PDFs & Local Retrieval (F008)

**Feature**: [spec.md](spec.md) · **Plan**: [plan.md](plan.md) · **Research**: [research.md](research.md)

## 1. SQLite Schema (`workspace.sqlite`)

New migration: `src/LexScholar.Infrastructure/Migrations/DocumentRetrievalIndex.fs` (`Migration("20261209000000_DocumentRetrievalIndex")`).

All tables below store **derived, locally rebuildable** retrieval data and are **excluded from F002 `LibraryExport` ZIP archives** (see [research.md §R4](research.md#r4-library-export-libraryexport-zero-duplication-policy)). All rows tied to a document are removed atomically via `ON DELETE CASCADE` (plus FTS5 delete triggers) when a `LibraryDocuments` row is deleted.

### 1.1 `DocumentIndexStates`

Tracks the local indexing status and page readability counts for each library document (at most one row per `LibraryDocuments` row).

| Column | SQL Type | Constraints | Notes |
|---|---|---|---|
| `DocumentId` | `TEXT` | `NOT NULL PRIMARY KEY`, `FOREIGN KEY (DocumentId) REFERENCES LibraryDocuments (Id) ON DELETE CASCADE` | Canonical lowercase hyphenated GUID (`D` format via `CanonicalGuidConverter`). |
| `Status` | `TEXT` | `NOT NULL`, `CHECK (Status IN ('pending', 'indexed', 'failed'))` | No persisted `'indexing'` state; crashes safely resume any `'pending'` or missing rows on restart. |
| `IndexedPageCount` | `INTEGER` | `NOT NULL DEFAULT 0`, `CHECK (IndexedPageCount >= 0)` | Number of pages extracted (`= LibraryDocuments.PageCount` when `Status = 'indexed'`). |
| `ReadablePageCount` | `INTEGER` | `NOT NULL DEFAULT 0`, `CHECK (ReadablePageCount >= 0)` | Pages with at least one letter or digit (`Summaries.readability` rule). |
| `UnreadablePageCount` | `INTEGER` | `NOT NULL DEFAULT 0`, `CHECK (UnreadablePageCount >= 0)` | Image-only or blank pages (`IndexedPageCount = ReadablePageCount + UnreadablePageCount` when `Status = 'indexed'`). |
| `IndexVersion` | `INTEGER` | `NOT NULL DEFAULT 1`, `CHECK (IndexVersion >= 1)` | Current version is `1`; supports automatic future backfill if extraction/tokenization rules change. |
| `UpdatedUtc` | `TEXT` | `NOT NULL` | Round-trip UTC ISO-8601 timestamp (`UtcDateTimeOffsetConverter`). |
| `ErrorCode` | `TEXT` | `NULL`, `CHECK (ErrorCode IS NULL OR ErrorCode IN ('document_unavailable', 'extraction_failed'))` | Sanitized code only when `Status = 'failed'`; never stores raw exceptions or filesystem paths. |

Additional table constraint:
- `CHECK ((Status = 'failed' AND ErrorCode IS NOT NULL) OR (Status <> 'failed' AND ErrorCode IS NULL))`
- `CHECK (IndexedPageCount = ReadablePageCount + UnreadablePageCount)`

### 1.2 `DocumentPages`

Stores normalized per-page extracted text and readability flag for each indexed document. Acts as the external content table for `DocumentPagesFts` and serves F011's `GetPageTexts` grounding seam.

| Column | SQL Type | Constraints | Notes |
|---|---|---|---|
| `Id` | `INTEGER` | `NOT NULL PRIMARY KEY AUTOINCREMENT` | Integer `rowid` backing `DocumentPagesFts` (`content_rowid='Id'`). |
| `DocumentId` | `TEXT` | `NOT NULL`, `FOREIGN KEY (DocumentId) REFERENCES LibraryDocuments (Id) ON DELETE CASCADE` | Canonical lowercase hyphenated GUID (`D` format). |
| `PageNumber` | `INTEGER` | `NOT NULL`, `CHECK (PageNumber >= 1)` | 1-based physical PDF page number. |
| `IsReadable` | `INTEGER` | `NOT NULL`, `CHECK (IsReadable IN (0, 1))` | `1` iff page text contains at least one Unicode letter or digit (`Char.IsLetterOrDigit`); `0` for image-only/blank pages. |
| `CharCount` | `INTEGER` | `NOT NULL`, `CHECK (CharCount >= 0)` | Character length of normalized `Text`. |
| `Text` | `TEXT` | `NOT NULL` | Normalized page text (control characters removed, whitespace collapsed via `PdfText.normalise`); empty string `""` when `IsReadable = 0`. |

Indexes & uniqueness:
- `UNIQUE (DocumentId, PageNumber)` (unique index `IX_DocumentPages_DocumentId_PageNumber`)
- Partial index for fast unreadable-page lookup per document: `CREATE INDEX IX_DocumentPages_Unreadable ON DocumentPages (DocumentId, PageNumber) WHERE IsReadable = 0;`

### 1.3 `DocumentPagesFts` (External-Content FTS5 Virtual Table) & Sync Triggers

```sql
CREATE VIRTUAL TABLE DocumentPagesFts USING fts5(
    Text,
    content='DocumentPages',
    content_rowid='Id',
    tokenize='unicode61 remove_diacritics 2'
);

CREATE TRIGGER TR_DocumentPages_AI AFTER INSERT ON DocumentPages BEGIN
    INSERT INTO DocumentPagesFts(rowid, Text) VALUES (new.Id, new.Text);
END;

CREATE TRIGGER TR_DocumentPages_AD AFTER DELETE ON DocumentPages BEGIN
    INSERT INTO DocumentPagesFts(DocumentPagesFts, rowid, Text) VALUES('delete', old.Id, old.Text);
END;

CREATE TRIGGER TR_DocumentPages_AU AFTER UPDATE ON DocumentPages BEGIN
    INSERT INTO DocumentPagesFts(DocumentPagesFts, rowid, Text) VALUES('delete', old.Id, old.Text);
    INSERT INTO DocumentPagesFts(rowid, Text) VALUES (new.Id, new.Text);
END;
```

- **Deletion cascade guarantee**: When `LibraryRepository.removeMetadata` deletes a `LibraryDocuments` row inside a SQLite transaction (with `ForeignKeys = true`), SQLite cascades the delete to both `DocumentIndexStates` and `DocumentPages`, and fires `TR_DocumentPages_AD` for every deleted `DocumentPages` row so all postings are atomically removed from `DocumentPagesFts`.
- **`LibraryDeletionRepository.metadataAbsent` update**: Additionally verifies zero rows exist for `documentId` in `DocumentIndexStates` and `DocumentPages`.
- **Pending-deletion read exclusion**: All retrieval queries (`search`, `getScopeCoverage`, `getDocumentIndex`, `getPageTexts`) exclude any `DocumentId` present in `DeletionItems` with `Status <> 'deleted'`.

### 1.4 Existing `DocumentSummaries` Table (Unchanged — `version: 1`)

No schema or JSON version change is required for `DocumentSummaries`:
- `PagesCovered: int list` already records the exact sorted 1-based physical pages summarized (for example `[105; 110; 118]`).
- `UnreadablePages: int list` already records any unreadable pages from the selected input set.
- Partial coverage is derived directly from comparing `PagesCovered.Length + UnreadablePages.Length < LibraryDocument.PageCount`.
- Existing F002 `LibraryExport` (`manifest.json` v1 and `summaries/<project>/<document>.txt`) exports partial summaries of >100-page PDFs with zero format changes.

---

## 2. Domain Types (`src/LexScholar.Domain/Retrieval.fs`)

### 2.1 Retrieval Query & Scope

- `RetrievalScope`:
  - `Library`
  - `Project of projectId: Guid`
  - `Document of documentId: Guid`
- `QueryClause`:
  - `Term of text: string`
  - `Prefix of text: string` (at least 2 alphanumeric chars before trailing `*`)
  - `Phrase of terms: string list` (non-empty ordered terms from `"..."`)
- `ParsedQuery`:
  - `{ Raw: string; Clauses: QueryClause list; FtsExpression: string }`
- `QueryError`:
  - `EmptyQuery`
  - `QueryTooLong of maximumCharacters: int` (`maximumCharacters = 500`)
  - `NoSearchableTerms`
  - `TooManyClauses of maximumClauses: int` (`maximumClauses = 20`)
- `RetrievalQuery.parse : string -> Result<ParsedQuery, QueryError>`

### 2.2 Search Results & Index Coverage

- `SnippetSegment`: `{ Text: string; IsMatch: bool }`
- `RetrievedPassage`:
  - `{ DocumentId: Guid; OriginalFileName: string; PageCount: int; PageNumber: int; Score: float; Snippet: SnippetSegment list }`
- `IndexStatus`:
  - `Pending`
  - `Indexed`
  - `Failed of errorCode: string`
- `DocumentIndexInfo`:
  - `{ DocumentId: Guid; Status: IndexStatus; TotalPages: int; IndexedPages: int; ReadablePages: int; UnreadablePages: int; UnreadablePageNumbers: int list; UpdatedUtc: DateTimeOffset option }`
- `ScopeIndexCoverage`:
  - `{ TotalDocuments: int; IndexedDocuments: int; PendingDocuments: int; FailedDocuments: int; UnreadablePages: int; DocumentsWithUnreadablePages: int; FullyUnreadableDocuments: int }`
- `RetrievalPage`:
  - `{ Hits: RetrievedPassage list; TotalHits: int; Limit: int; Offset: int; Coverage: ScopeIndexCoverage }`
- `IndexedPageContent` (F011 grounding seam):
  - `{ DocumentId: Guid; OriginalFileName: string; PageNumber: int; Text: string }`

### 2.3 Bounded Page Selection (US2)

- `PageSelection.maximumPages = 100`
- `PageSelectionError`:
  - `EmptySelection`
  - `TooManySelectedPages of maximumPages: int`
  - `PageOutOfRange of page: int * totalPages: int`
  - `InvalidSyntax`
- `PageSelection.validate : totalPages: int -> pages: int list -> Result<int list, PageSelectionError>`
  - Rejects empty list, any page `< 1` or `> totalPages`, deduplicates, sorts ascending, and rejects `unique.Length > 100`.
- `PageSelection.parseRangeExpression : totalPages: int -> input: string -> Result<int list, PageSelectionError>`
  - Accepts comma- or semicolon-separated physical page numbers and inclusive ranges (e.g., `"1-25, 42, 105-120"`), rejects malformed tokens, inverted ranges (`20-10`), or selections exceeding `100` unique pages, and returns the deduplicated ascending-sorted `int list`.

---

## 3. State Transitions

### 3.1 Document Index Lifecycle

```text
[LibraryDocument inserted (no DocumentIndexStates row)]
        │  (import commit or startup backfill scan)
        ▼
    Pending  ◄───────────────────────────────────────┐
        │                                            │
        │  (RetrievalIndexer opens verified PDF,     │  (POST /api/retrieval/reindex
        │   extracts all pages, acquires Mutation    │   re-enqueues Failed/Pending)
        │   & rechecks not pending deletion)         │
        ├──── success ───► Indexed                   │
        │                    │                       │
        └──── PDF missing/corrupt ───► Failed ───────┘
                                         │
        (Any state) ── LibraryDeletion ──┴──► [Fenced; ON DELETE CASCADE removes
                                               DocumentIndexStates, DocumentPages,
                                               and DocumentPagesFts postings]
```

### 3.2 Large-PDF Summary Lifecycle

- Identical to F004/F006/F013 `SummaryJobs` + `SummaryProviderAccess.Vault`:
  1. `POST .../summary` (with optional `selectedPages`) -> local validation (`PageSelection.validate` when provided; `<= 100` check when omitted) -> `VerifiedDocumentContent` + `PdfText.extractSelectedPages` -> `Summaries.readability` -> `SummaryProviderAccess.prepareSend` (`409 confirmation_required` for unconfirmed cloud providers; skipped for local loopback providers) -> background `Summarize.summarizeWithInstruction` -> validated `StoredSummary` committed atomically to `DocumentSummaries`.
  2. `POST .../summary/regenerate` (with optional `selectedPages` + optional `instruction`) -> requires existing saved summary, fresh `confirmSend: true` for cloud providers, leaves durable saved summary untouched until validated completion, supports non-destructive `POST .../summary/cancel`.
