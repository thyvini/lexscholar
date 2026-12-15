# Data Model: Grounded Questions and Answers (F011)

**Feature**: `011-questions-and-answers` | **Date**: 2026-12-14

## Domain Types (`src/LexScholar.Domain/Questions.fs`)

- **`QuestionText`** (smart constructor):
  - `Value: string` — trimmed, `1..1_000` characters, no NUL (`\0`) bytes.
  - `QuestionValidationError`: `BlankQuestion | QuestionTooLong | InvalidQuestionCharacter`.
- **`EvidencePassage`**:
  - `DocumentId: Guid`
  - `OriginalFileName: string`
  - `PageNumber: int` (`>= 1`)
  - `Text: string` (bounded to `2_500` chars per passage; total selection bounded to `12` passages and `24_000` chars).
- **`EvidencePreviewItem`**:
  - `DocumentId: Guid`
  - `FileName: string`
  - `PageNumber: int`
- **`StoredAnswerCitation`**:
  - `DocumentId: Guid`
  - `OriginalFileName: string` (immutable snapshot captured when answered)
  - `PageNumber: int`
- **`ResolvedAnswerCitation`**:
  - `DocumentId: Guid`
  - `OriginalFileName: string`
  - `PageNumber: int`
  - `Status: CitationStatus` (`Available | Unassociated | DocumentDeleted`, reused from `Domain/Notebook.fs`)
  - `ContentUrl: string option` (`Some "/api/documents/{documentId:D}/content#page={pageNumber}"` for `Available | Unassociated`; `None` for `DocumentDeleted`)
- **`StoredAnswerPoint` / `ResolvedAnswerPoint`**:
  - `Text: string`
  - `Citations: StoredAnswerCitation list` / `ResolvedAnswerCitation list`
- **`QaCoverageSnapshot`**:
  - `TotalDocuments: int`
  - `IndexedDocuments: int`
  - `PendingDocuments: int`
  - `FailedDocuments: int`
  - `UnreadablePages: int`
- **`QaProvenance`**:
  - `ProviderLabel: string`
  - `ServiceHost: string`
  - `Model: string`
  - `InspectedPassageCount: int`
  - `InspectedDocumentCount: int`
- **`StoredQaEntry` / `ResolvedQaEntry`**:
  - `Id: Guid`
  - `Scope: RetrievalScope` (`Library | Project of Guid | Document of Guid`, reused from `Domain/Retrieval.fs`)
  - `ScopeDocumentFileName: string option` (snapshotted when `Scope = Document _`)
  - `Question: string`
  - `InsufficientEvidence: bool`
  - `Points: StoredAnswerPoint list` / `ResolvedAnswerPoint list`
  - `DroppedCitationsCount: int`
  - `Coverage: QaCoverageSnapshot`
  - `Provenance: QaProvenance`
  - `CreatedUtc: DateTimeOffset`

## SQLite Storage (`QaEntries` — Migration `20261214000000_QaEntries`)

| Column | SQLite Type | Constraints | Notes |
| --- | --- | --- | --- |
| `Id` | `TEXT` | `PRIMARY KEY` | Canonical UUID (`D` format) |
| `ScopeKind` | `TEXT` | `NOT NULL` | `"library"`, `"project"`, or `"document"` |
| `ProjectId` | `TEXT` | `NULL`, `FK -> ResearchProjects(Id) ON DELETE CASCADE` | Non-null iff `ScopeKind = "project"` |
| `DocumentId` | `TEXT` | `NULL` (no FK) | Non-null iff `ScopeKind = "document"`; no FK so library deletion never cascades |
| `ScopeDocumentFileName` | `TEXT` | `NULL` | Snapshotted original filename for `document` scope |
| `Question` | `TEXT` | `NOT NULL` | Validated trimmed question (`1..1_000` chars) |
| `PayloadJson` | `TEXT` | `NOT NULL` | Fail-closed `version: 1` JSON payload (`points`, `insufficientEvidence`, `droppedCitationsCount`, `coverage`, `provenance`) |
| `CreatedUtc` | `TEXT` | `NOT NULL` | ISO-8601 round-trip UTC timestamp |

**Indexes**:
- `IX_QaEntries_CreatedUtc_Id` on `(CreatedUtc, Id)` (for library/all history ordering `CreatedUtc DESC, Id ASC`)
- `IX_QaEntries_ProjectId_CreatedUtc_Id` on `(ProjectId, CreatedUtc, Id)`
- `IX_QaEntries_DocumentId_CreatedUtc_Id` on `(DocumentId, CreatedUtc, Id)`

## Dynamic Citation Status Resolution

For each `StoredAnswerCitation` on read or export:
1. Look up `citation.DocumentId` in `LibraryDocuments`:
   - If absent → `CitationStatus.DocumentDeleted`, `ContentUrl = None`, `pdfPath = null`.
   - If present and the Q&A entry is `Project(projectId)`:
     - If `citation.DocumentId ∈ ProjectDocuments(projectId)` → `CitationStatus.Available`.
     - Else → `CitationStatus.Unassociated` (still clickable via `/api/documents/{id}/content#page={n}`, `pdfPath` populated in export).
   - If present and the Q&A entry is `Library` or `Document _`:
     - `CitationStatus.Available`.
