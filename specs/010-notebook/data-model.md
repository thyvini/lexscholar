# Data Model: Project Notebook (F010)

**Feature**: [spec.md](spec.md) · **Plan**: [plan.md](plan.md)

## 1. SQLite Schema (`workspace.sqlite`)

New migration: `src/LexScholar.Infrastructure/Migrations/ProjectNotes.fs` (`Migration("20261210000000_ProjectNotes")` — if F008 merges an earlier migration onto `release/0.8.0` with timestamp `>= 20261210000000`, advance F010's timestamp strictly past it).

### `ProjectNotes`

Stores researcher-authored local notes scoped to a single research project. Included in `LibraryExport` ZIP archives (`manifest.json` `"notes"` + `notes/{projectId:D}/{noteId:D}.md`).

| Column | SQL Type | Constraints | Notes |
|---|---|---|---|
| `Id` | `TEXT` | `NOT NULL PRIMARY KEY` | Canonical lowercase hyphenated GUID (`D` format via `CanonicalGuidConverter`), client-independent server-generated UUID. |
| `ProjectId` | `TEXT` | `NOT NULL`, `FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE` | Canonical lowercase hyphenated GUID (`D` format). Deleting a project cascades cleanly to all its notes. |
| `Title` | `TEXT` | `NOT NULL`, `CHECK (length(trim(Title)) > 0)` | Trimmed non-empty note title (`1..200` chars enforced in Domain). |
| `Body` | `TEXT` | `NOT NULL` | Plain-text / Markdown-friendly body with normalized `\n` line endings (`0..100_000` chars enforced in Domain). |
| `Citations` | `TEXT` | `NOT NULL` | Versioned JSON envelope (`version: 1`) holding ordered `StoredNoteCitation` items (max `50`). **No FK to `LibraryDocuments` or `ProjectDocuments`** so removing/deleting a PDF never blocks deletion or silently wipes citation provenance. |
| `CreatedUtc` | `TEXT` | `NOT NULL` | Round-trip UTC ISO-8601 timestamp (`UtcDateTimeOffsetConverter`). Immutable after creation. |
| `UpdatedUtc` | `TEXT` | `NOT NULL` | Round-trip UTC ISO-8601 timestamp (`UtcDateTimeOffsetConverter`). Updated on every `PUT`. |

**Index**:
- `IX_ProjectNotes_ProjectId_UpdatedUtc` on `ProjectNotes (ProjectId, UpdatedUtc, Id)` — supports fast per-project listing ordered by `UpdatedUtc DESC, Id ASC`.

### `Citations` Column JSON Shape (`version: 1`)

```json
{
  "version": 1,
  "items": [
    {
      "documentId": "99999999-8888-7777-6666-555555555555",
      "documentFileName": "artigo.pdf",
      "pageNumber": 4,
      "label": "Definição principal"
    }
  ]
}
```

- `version`: required integer; MUST equal `1`. Any unknown version or malformed JSON raises `InvalidDataException` on read/export (fail-closed, matching `SummaryRepository.deserialize`).
- `items`: required JSON array (`0..50` elements):
  - `documentId`: required non-empty canonical GUID (`D` format).
  - `documentFileName`: required non-empty string snapshotted from `LibraryDocumentRow.OriginalFileName` by the server at save time (never accepted from client payloads).
  - `pageNumber`: required integer `>= 1`.
  - `label`: optional nullable string (`None` when null/blank; trimmed `<= 200` chars).

## 2. Size Bounds & Validation Rules (`src/LexScholar.Domain/Notebook.fs`)

| Field | Bound / Rule | Validation Error |
|---|---|---|
| `Title` | Required; trimmed length `1..200` chars; no NUL (`\u0000`) chars | `MissingTitle` / `TitleTooLong` / `InvalidRequest` |
| `Body` | Optional (may be empty `""`); `\r\n`/`\r` normalized to `\n`; length `0..100_000` chars; no NUL (`\u0000`) chars | `BodyTooLong` / `InvalidRequest` |
| `Citations` count | `0..50` items per note | `TooManyCitations` |
| `Citation.DocumentId` | Must be non-empty (`<> Guid.Empty`) | `InvalidCitationDocument` |
| `Citation.PageNumber` | Must be integer `>= 1` | `InvalidCitationPage` |
| `Citation.Label` | Optional; trimmed; `None` if blank; max `200` chars; no NUL (`\u0000`) chars | `CitationLabelTooLong` / `InvalidRequest` |
| Citation uniqueness | Unique `(DocumentId, PageNumber)` within a single note | `DuplicateCitation` |
| Citation document membership | On create, and for any newly added or page-changed `(DocumentId, PageNumber)` on update: `DocumentId` MUST exist in `ProjectDocuments` for `ProjectId` AND NOT be pending library deletion (`LibraryDeletionRepository.isPending`) | `CitationDocumentNotInProject` |
| Citation page range | For every validated citation above: `1 <= PageNumber <= LibraryDocument.PageCount` | `CitationPageOutOfRange` |
| HTTP request payload | `POST` and `PUT` body capped at `262_144` bytes (256 KiB) | `RequestTooLarge` (`400 invalid_note` / `reason: "request_too_large"`) |

### Validation Precedence (Create & Update)

1. **Pure input validation (`Domain.Notebook`)**: validate `Title`, `Body`, `Citations` count (`<= 50`), non-empty `DocumentId`, `PageNumber >= 1`, `Label` bounds, and `(DocumentId, PageNumber)` uniqueness within the submitted list (duplicate pairs are always rejected before historical lookup).
2. **Ownership lookup**: verify `ProjectId` exists (`ProjectNotFound`), and on `PUT` verify `(ProjectId, NoteId)` exists (`NoteNotFound`).
3. **Citation resolution & snapshotting**:
   - On `PUT`, if `(DocumentId, PageNumber)` already existed on the current stored note, retain its snapshotted `DocumentFileName` and apply the newly validated `Label` (or omit it if removed by the researcher).
   - Otherwise (all citations on `POST`, and any newly added or page-changed `(DocumentId, PageNumber)` on `PUT`), verify `(ProjectId, DocumentId)` exists in `ProjectDocuments`, `not (IsPendingDeletion DocumentId)`, and `1 <= PageNumber <= LibraryDocument.PageCount`, snapshotting `LibraryDocument.OriginalFileName` (which is immutable on `LibraryDocuments`).

## 3. Domain Types (`src/LexScholar.Domain/Notebook.fs`)

- `CitationInput`: `{ DocumentId: Guid; PageNumber: int; Label: string option }`
- `StoredNoteCitation`: `{ DocumentId: Guid; DocumentFileName: string; PageNumber: int; Label: string option }`
- `CitationStatus`:
  - `Available` — document exists in `LibraryDocuments`, is not pending library deletion, and is associated with `ProjectId` in `ProjectDocuments`
  - `Unassociated` — document exists in `LibraryDocuments`, is not pending library deletion (PDF still readable), and is no longer in `ProjectDocuments` for `ProjectId`
  - `DocumentDeleted` — document no longer exists in `LibraryDocuments` or is pending library deletion (already inaccessible via `/api/documents/{id}/content`)
- `ResolvedNoteCitation`:
  - `{ DocumentId: Guid; DocumentFileName: string; PageNumber: int; Label: string option; Status: CitationStatus; ContentUrl: string option }`
  - `ContentUrl`: `Some $"/api/documents/{documentId:D}/content#page={pageNumber}"` when `Available | Unassociated`; `None` when `DocumentDeleted`.
- `ProjectNote`:
  - `{ Id: Guid; ProjectId: Guid; Title: string; Body: string; Citations: ResolvedNoteCitation list; CreatedUtc: DateTimeOffset; UpdatedUtc: DateTimeOffset }`
- `NoteBlock` (safe structured rendering, zero raw HTML):
  - `Heading of level: int * text: string` (level `1..3`)
  - `BulletList of items: string list`
  - `Quote of lines: string list`
  - `Paragraph of lines: string list`
- `NoteValidationError`:
  - `MissingTitle | TitleTooLong | BodyTooLong | TooManyCitations | DuplicateCitation | InvalidCitationDocument | InvalidCitationPage | CitationLabelTooLong | CitationDocumentNotInProject | CitationPageOutOfRange | InvalidRequest | RequestTooLarge`

## 4. Citation Lifecycle & State Transitions

1. **Citation added on create/edit**:
   - Server verifies `(ProjectId, DocumentId)` exists in `ProjectDocuments`, `not (isPending DocumentId)`, and `1 <= PageNumber <= LibraryDocument.PageCount`.
   - Server snapshots `DocumentFileName <- LibraryDocument.OriginalFileName` and persists into `ProjectNotes.Citations`.
   - Resolved status: `Available`, `ContentUrl = Some "/api/documents/{id:D}/content#page={n}"`.
2. **Cited PDF removed from project (`DELETE /api/projects/{projectId}/documents/{documentId}`)**:
   - `ProjectNotes` row is untouched.
   - Subsequent note reads resolve status to `Unassociated`, keeping `ContentUrl = Some "/api/documents/{id:D}/content#page={n}"` and displaying the current `LibraryDocument.OriginalFileName` alongside the Portuguese `"Removido deste projeto (disponível na biblioteca)"` indicator.
   - Editing the note's title/body/label keeps that historical `(DocumentId, PageNumber)` pair valid; removing it explicitly removes it from `Citations`.
3. **Cited PDF permanently deleted from library (F002 `LibraryDeletion`)**:
   - `LibraryRepository.removeMetadata` deletes `ProjectDocuments` and `LibraryDocuments` with zero FK errors (`ProjectNotes` has no FK to `LibraryDocuments`).
   - Subsequent note reads resolve status to `DocumentDeleted`, `ContentUrl = None`, rendering non-clickable text using the snapshotted `DocumentFileName` + `p. {pageNumber}` + Portuguese `"Documento excluído da biblioteca"`.
   - Editing the note's title/body retains unchanged historical citations (while rejecting newly adding a deleted or pending-deletion document).
   - `LibraryExport` emits `status: "document_deleted"` and `pdfPath: null` in `manifest.json` and `[Documento excluído da biblioteca]` in `notes/{projectId:D}/{noteId:D}.md`.
4. **Research project deleted (storage cascade)**:
   - `ResearchProjects` deletion triggers SQLite `ON DELETE CASCADE` on `ProjectNotes(ProjectId)`, removing all notes for that project with zero orphans.
