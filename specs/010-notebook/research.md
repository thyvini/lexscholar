# Research & Design Decisions: Project Notebook (F010)

**Feature**: [spec.md](spec.md) · **Plan**: [plan.md](plan.md)

## R1. Note Format & Zero-Dependency Safe Rendering

- **Decision**: Store researcher notes as raw UTF-8 plain-text / Markdown-friendly strings (`Title`: `1..200` trimmed chars; `Body`: `0..100_000` chars with line endings normalized to `\n`) and parse `Body` at render time using a small, pure, zero-dependency block parser in `src/LexScholar.Domain/Notebook.fs` (`NoteBlock`: `Heading of level: int * text: string` for `#`/`##`/`###`, `BulletList of items: string list` for `-`/`*` runs, `Quote of lines: string list` for `>` runs, and `Paragraph of lines: string list`). Render every block strictly through Bolero's `text` nodes (never `RawHtml` / `MarkupString`).
- **Rationale**: Satisfies the owner's zero-new-NuGet-packages constraint and Constitution Principle V (simplicity) while eliminating raw HTML / XSS injection by construction — `<script>`, `<img onerror=...>`, and `javascript:` strings always render as literal text. Preserving raw user text in SQLite ensures lossless editing and clean UTF-8 Markdown export without round-trip loss. Mirrors the safe structured-block rendering idiom already proven in F007 (`GoogleDocBlock` in `src/LexScholar.Client/App.fs`).
- **Alternatives considered**:
  - Adding `Markdig` + an HTML sanitizer NuGet package: rejected because it adds external dependencies, introduces HTML sanitization attack surface, and violates the zero-new-NuGet constraint.
  - Plain `<pre>`/`white-space: pre-wrap` text only: viable fallback, but loses readable visual hierarchy for headings, bullet lists, and blockquotes that researchers naturally type in Markdown-friendly notes; a ~60-line pure F# block parser delivers clean structured reading with zero risk.
  - Parsing arbitrary inline Markdown `[label](url)` links inside `Body`: rejected because untrusted user-typed URLs introduce `javascript:`/external-link validation complexity and distract from F010's verified PDF page citations; all clickable links remain structured verified citations.

## R2. Citation Storage Model & Non-Destructive Handling on Document Removal or Deletion

- **Decision**: Store notes in one SQLite table `ProjectNotes` (`Id` PK, `ProjectId` FK to `ResearchProjects(Id) ON DELETE CASCADE`, `Title`, `Body`, `Citations` JSON `version: 1`, `CreatedUtc`, `UpdatedUtc`) with **no foreign key** from citations to `LibraryDocuments` or `ProjectDocuments`. Each persisted citation stores `{ documentId, documentFileName, pageNumber, label }` where `documentFileName` is snapshotted by the server from `LibraryDocumentRow.OriginalFileName` at save time (never trusted from client input).
  - **Dynamic status resolution on read and export**:
    - Document exists in `LibraryDocuments` AND is associated in `ProjectDocuments` for `ProjectId` → `Available` (`contentUrl = "/api/documents/{documentId:D}/content#page={pageNumber}"`, clickable `_blank`/`noopener`, export `pdfPath = "pdf/{documentId:D}.pdf"`).
    - Document exists in `LibraryDocuments` but is no longer in `ProjectDocuments` for `ProjectId` → `Unassociated` (`contentUrl = "/api/documents/{documentId:D}/content#page={pageNumber}"`, still clickable with explicit Portuguese disclosure `"Removido deste projeto (disponível na biblioteca)"`, export `status = "unassociated"`, `pdfPath = "pdf/{documentId:D}.pdf"`).
    - Document no longer exists in `LibraryDocuments` (deleted via F002 library deletion) → `DocumentDeleted` (`contentUrl = null`, rendered non-clickable with preserved `documentFileName` + `p. {pageNumber}` + Portuguese disclosure `"Documento excluído da biblioteca"`, export `status = "document_deleted"`, `pdfPath = null`).
  - **Write validation rule (create vs. update)**:
    - On `POST` (create), every citation must reference a document currently associated with `projectId` in `ProjectDocuments`, not pending library deletion (`not (LibraryDeletionRepository.isPending ...)`), with `1 <= pageNumber <= doc.PageCount`, and unique `(documentId, pageNumber)` within the note (max `50` citations).
    - On `PUT` (update), any **newly added or page-changed** `(documentId, pageNumber)` citation must pass the same strict validation, while **unchanged historical `(documentId, pageNumber)` pairs** already stored on that note are preserved with their original snapshotted `documentFileName` (and may still be removed by the researcher or have their optional `label` edited).
- **Rationale**: Inspecting `src/LexScholar.Infrastructure/LibraryRepository.fs` (`removeMetadata`) and `WorkspaceDb.fs` (`ForeignKeys = true`) shows that `LibraryRepository.removeMetadata` runs `ExecuteDelete()` on `ProjectDocuments` then `LibraryDocuments`. A `RESTRICT` FK on `DocumentId` would break F002 library deletion; a `CASCADE` FK would silently erase researcher citations (violating Constitution Principles I and II). Storing versioned `Citations` JSON (`version: 1`, fail-closed on unknown version like `DocumentSummaries.Content` in `SummaryRepository.fs`) keeps note writes atomic in one row, requires zero changes to `LibraryDeletionRepository.fs`, preserves scholarly provenance when sources disappear, and lets researchers edit existing notes even after citing a now-deleted PDF.
- **Alternatives considered**:
  - Separate normalized `ProjectNoteCitations` table with `ON DELETE SET NULL` on `DocumentId`: rejected because losing `DocumentId` prevents correlating citations with `LibraryDocuments` or `manifest.json` after re-checking, adds multi-row sync complexity on every note update, and still requires a `DocumentFileName` snapshot column anyway.
  - Separate `ProjectNoteCitations` table with no FK to `LibraryDocuments`: workable, but adds a second table, snapshot entity, and delete+reinsert transaction choreography without any cross-project citation query requirement in F010 (YAGNI per Constitution Principle V).
  - Re-validating all citations against `ProjectDocuments` on every `PUT`: rejected because removing or deleting a PDF would permanently lock the researcher out of fixing a typo in their note unless they deleted their historical citation.

## R3. `LibraryExport` ZIP Integration & Backward-Compatible Manifest

- **Decision**:
  - Extend `LibraryExportSnapshot.read` (inside the existing single deferred SQLite WAL read transaction) to load all `ProjectNotes`, deserialize `Citations` using `ProjectNoteRepository.deserializeCitations` (failing closed with `InvalidDataException` on unknown versions, matching `SummaryRepository.deserialize`), and expand the snapshot's included `projectIds` set to `associations.ProjectId ∪ notes.ProjectId`.
  - Keep `LibraryExport.buildWith`'s existing empty check (`if snapshot.Documents.IsEmpty then Error EmptyLibrary`) so `POST /api/library/export` remains gated on having at least one PDF in the library (owner decision, 2026-12-09), returning `409 empty_library` even when project notes exist without any PDFs. Whenever at least one PDF exists in the library, the archive includes all stored project notes (including from projects with zero associated PDFs).
  - Keep `manifest.json` at `format: "lexscholar-library"`, `version: 1` with an **additive** top-level `"notes"` array (preserving 100% compatibility of `documents`, `projects`, and `associations`), and emit one UTF-8 (no BOM) Markdown file per note at UUID-only path `notes/{projectId:D}/{noteId:D}.md`.
  - Update `README.txt` inside the ZIP to explicitly distinguish researcher-authored notes (`"Notas: redigidas pelo pesquisador em notes/<projeto>/<nota>.md."`) from AI-generated summaries (`"Resumos: Gerado para sua revisão. Não verificado."`), upholding Constitution Principles I and III.
- **Rationale**: Using UUID-only archive paths (`notes/{projectId:D}/{noteId:D}.md`) matches `pdf/{id:D}.pdf` and `summaries/{projectId:D}/{documentId:D}.txt`, eliminating path traversal, OS-reserved filename bugs, and duplicate-title collisions across Linux and macOS. Capturing notes in the exact same deferred WAL transaction as documents/associations guarantees that citation statuses (`available`, `unassociated`, `document_deleted`) are 100% consistent with the PDFs and associations written into that ZIP.
- **Alternatives considered**:
  - Bumping `manifest.json` to `version: 2`: rejected as unnecessary churn because `"notes"` is purely additive and existing fields (`documents`, `projects`, `associations`) remain identical.
  - Using slugified note titles as ZIP filenames (`notes/<project>/<slug>.md`): rejected because untrusted titles require collision disambiguation, Unicode/OS filename sanitization, and diverge from F002's established UUID-only path security invariant.
  - Relaxing `EmptyLibrary` to allow notes-only exports (`snapshot.Documents.IsEmpty && snapshot.Notes.IsEmpty`): rejected by owner decision (2026-12-09) in favor of keeping `POST /api/library/export` gated on having at least one PDF in the library.

## R4. Thin `NotebookView.fs` UI Seam & Mutual View Exclusion in `App.fs`

- **Decision**: Split client responsibilities into two dedicated modules compiled before `App.fs`:
  1. `src/LexScholar.Client/Notebook.fs`: pure Elmish `Model`, `Message`, `Effect`, `initial`, `update` (zero `HttpClient` or Bolero DOM imports, fast-tested in `tests/LexScholar.Browser.Tests/NotebookStateTests.fs`).
  2. `src/LexScholar.Client/NotebookView.fs` (compiled after `FailureTexts.fs` and before `App.fs`): owns all Bolero HTML rendering (`sidebar` entry in `aside.document-column` and `mainView` in `main[data-testid="main"]`), leaving `App.fs` with only a minimal seam (`NotebookApi` HTTP helpers, `State.Notebook`, `Msg.NotebookMsg`, `notebookCommand`, mutually exclusive view switching, and two function calls to `NotebookView.sidebar` and `NotebookView.mainView`).
- **Rationale**: `src/LexScholar.Client/App.fs` is already ~2,250 lines. Extracting `NotebookView.fs` keeps `App.fs` maintainable, avoids merge conflicts with parallel F008 work, and adheres cleanly to Bolero/Elmish's functional-first module boundaries.
- **Alternatives considered**:
  - Adding notebook views directly inside `App.fs` (as done for earlier features): rejected because it further bloats `App.fs` and increases merge friction with F008 on `release/0.8.0`.
  - Creating a separate Blazor component (`Component` subclass) with its own local state: rejected because LexScholar uses a single Elmish `State` + `update` loop so project switches, document removals, and library deletions coordinate cleanly without split state.

## R5. Coordination, Concurrency, and Independence from F008

- **Decision**:
  - Execute note `POST`, `PUT`, and `DELETE` mutations inside `LibraryCoordination.Mutation` (already injected into `Endpoints.fs`), matching `LibraryEndpoints` and `DocumentEndpoints`.
  - Name the EF Core migration `20261210000000_ProjectNotes` (or strictly later than the latest migration present on `release/0.8.0` when F010 begins implementation after F008), updating `WorkspaceDb.fs`, `WorkspaceDbModelSnapshot.fs`, and the three existing migration-list/count assertions in `DocumentSchemaTests.fs`, `WorkspaceDbTests.fs`, and `WorkspaceStartupTests.fs`.
  - Zero references to F007 (`GoogleDocs*`), F013 (`SummaryProvider*`), `SummaryJobs`, or F008.
- **Rationale**: Running note mutations under `LibraryCoordination.Mutation` guarantees that a note cannot add a citation to a document concurrently being admitted for F002 library deletion, while keeping F010 100% decoupled from F008 and AI summary workflows.
- **Alternatives considered**:
  - Adding a separate notebook lock: rejected because `LibraryCoordination.Mutation` already serializes workspace SQLite metadata mutations with negligible contention for a single researcher.
