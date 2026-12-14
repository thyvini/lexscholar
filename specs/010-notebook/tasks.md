---

description: "Dependency-ordered vertical-slice task list for F010 — Project Notebook"
---

# Tasks: Project Notebook (F010)

**Input**: Design documents from `specs/010-notebook/`

**Prerequisites**: [plan.md](plan.md), [spec.md](spec.md), [research.md](research.md), [data-model.md](data-model.md), [contracts/notebook-api.md](contracts/notebook-api.md), [quickstart.md](quickstart.md)

**Tests**: Test-first (RED → GREEN) per `AGENTS.md`. Every task delivers one cohesive vertical slice with tests tagged `Trait("Task", "Txxx")` so every PR builds with `-warnaserror` and passes full dual-lane CI (`linux-x64` + `macos-arm64`) with zero skips.

**Organization**: Foundational pure domain, application workflows, and SQLite `ProjectNotes` storage first (`T001`–`T003`), then User Story 1 MVP (`T004`–`T007`: HTTP endpoints, pure Elmish state, dedicated `NotebookView.fs` + thin `App.fs` seam, Chromium/Firefox US1 journeys), then User Story 2 (`T008`–`T010`: `LibraryExport` ZIP integration, non-destructive source removal/deletion & export contract verification, updated export copy + Chromium/Firefox US2 journey), and finally Polish/Docs (`T011`).

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (strictly disjoint file lists, no incomplete dependencies)
- **[Story]**: Maps to user stories in `spec.md` (`[US1]`, `[US2]`)

---

## Phase 1 & 2: Foundational (Blocking Prerequisites)

**Purpose**: Pure Notebook domain rules and safe block parser, Application CRUD/citation-resolution workflows, and SQLite `ProjectNotes` schema + repository (all additive — zero breakage to existing code and completely independent of F008).

- [x] T001 Implement pure Notebook domain types, validation, citation URL helper, and safe block parser in `src/LexScholar.Domain/Notebook.fs` (registered in `src/LexScholar.Domain/LexScholar.Domain.fsproj`): `CitationInput` (`DocumentId`, `PageNumber`, `Label option`), `StoredNoteCitation` (`DocumentId`, `DocumentFileName`, `PageNumber`, `Label option`), `CitationStatus` (`Available | Unassociated | DocumentDeleted`), `ResolvedNoteCitation` (`ContentUrl = Some $"/api/documents/{documentId:D}/content#page={pageNumber}"` when `Available | Unassociated`, `None` when `DocumentDeleted`), `ProjectNote`, `NoteValidationError` (`MissingTitle | TitleTooLong | BodyTooLong | TooManyCitations | DuplicateCitation | InvalidCitationDocument | InvalidCitationPage | CitationLabelTooLong | CitationDocumentNotInProject | CitationPageOutOfRange | InvalidRequest | RequestTooLarge`), input validation enforcing verbatim bounds (`Title`: required trimmed `1..200` chars with no NUL `\u0000`; `Body`: normalized `\r\n`/`\r` to `\n`, `0..100_000` chars with no NUL `\u0000`; `Citations`: `0..50` items, `DocumentId <> Guid.Empty`, `PageNumber >= 1`, optional trimmed `Label <= 200` chars with no NUL `\u0000` normalized to `None` when blank, unique `(DocumentId, PageNumber)` within the note), and pure zero-dependency `NoteBlock` parser (`Heading of level: int * text: string` for `#`/`##`/`###`, `BulletList of items: string list` for `-`/`*`, `Quote of lines: string list` for `>`, `Paragraph of lines: string list`, treating raw HTML/script syntax strictly as literal text); add unit tests in `tests/LexScholar.Domain.Tests/NotebookDomainTests.fs` (registered in `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`). ([evidence](evidence/t001-notebook-domain.md))

- [x] T002 Implement Notebook workflows and capability contracts in `src/LexScholar.Application/Notebook.fs` (registered in `src/LexScholar.Application/LexScholar.Application.fsproj`): `Store` capability record (`ProjectExists`, `ListNotes`, `FindNote`, `InsertNote`, `UpdateNote`, `DeleteNote`, `ProjectDocuments`, `LibraryDocuments`, `IsPendingDeletion`), `NotebookError` (`ProjectNotFound | NoteNotFound | InvalidNote of NoteValidationError`), and pure workflows `list` (ordered by `UpdatedUtc DESC, Id ASC`), `get`, `create`, `update`, `delete`, and dynamic citation status resolution (`Available | Unassociated | DocumentDeleted`), enforcing exact 3-step validation precedence on `create`/`update`: (1) pure domain validation including duplicate `(DocumentId, PageNumber)` rejection, (2) project/note ownership check, and (3) on `update` retaining unchanged historical `(DocumentId, PageNumber)` citations with their snapshotted `DocumentFileName` (allowing validated `Label` edits or explicit removal) while validating every new or page-changed citation (and all citations on `create`) against currently associated non-pending `ProjectDocuments` with `1 <= PageNumber <= LibraryDocument.PageCount` and snapshotting immutable `OriginalFileName` (preserving `CreatedUtc` and refreshing `UpdatedUtc` on `update`); add unit tests in `tests/LexScholar.Application.Tests/NotebookWorkflowTests.fs` (registered in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`). ([evidence](evidence/t002-notebook-app.md))

- [x] T003 Add SQLite `ProjectNotes` table (`Id TEXT NOT NULL PRIMARY KEY`, `ProjectId TEXT NOT NULL` FK to `ResearchProjects(Id) ON DELETE CASCADE`, `Title TEXT NOT NULL CHECK (length(trim(Title)) > 0)`, `Body TEXT NOT NULL`, `Citations TEXT NOT NULL`, `CreatedUtc TEXT NOT NULL`, `UpdatedUtc TEXT NOT NULL`, index `IX_ProjectNotes_ProjectId_UpdatedUtc` on `(ProjectId, UpdatedUtc, Id)`, with **no** FK to `LibraryDocuments` or `ProjectDocuments`) via `src/LexScholar.Infrastructure/Migrations/ProjectNotes.fs` (`Migration("20261210000000_ProjectNotes")`, or strictly after the latest migration on `release/0.8.0`), update `src/LexScholar.Infrastructure/WorkspaceDb.fs` (`ProjectNoteRow` + `OnModelCreating`) and `src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`, implement `src/LexScholar.Infrastructure/ProjectNoteRepository.fs` (`serializeCitations`/`deserializeCitations` enforcing `version = 1` and throwing `InvalidDataException` on unknown/malformed payloads, `listByProject`, `find`, `insert`, `update`, `delete`, `storeFor`) registered in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, update migration list and count assertions in `tests/LexScholar.Infrastructure.Tests/DocumentSchemaTests.fs`, `tests/LexScholar.Infrastructure.Tests/WorkspaceDbTests.fs`, and `tests/LexScholar.Server.Tests/WorkspaceStartupTests.fs`, and add schema/cascade/repository tests in `tests/LexScholar.Infrastructure.Tests/ProjectNoteRepositoryTests.fs` (registered in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`). ([evidence](evidence/t003-notebook-storage.md))

**Checkpoint**: Pure Notebook domain rules, safe block parser, Application CRUD/citation workflows, and SQLite `ProjectNotes` migration + repository pass `Domain.Tests`, `Application.Tests`, and `Infrastructure.Tests`.

---

## Phase 3: User Story 1 - Create, read, edit, and delete project notes with clickable PDF page citations (Priority: P1) 🎯 MVP

**Goal**: Deliver full local project note CRUD with safe structured Markdown-friendly rendering, verified clickable PDF page citations opening in a new browser tab (`_blank`/`noopener`), inline delete confirmation, and Brazilian Portuguese UI via a dedicated `NotebookView.fs` seam.

**Independent Test**: On a workspace with a project and an associated PDF, create a note with Markdown-friendly blocks, literal `<script>` text, and a verified PDF page citation; verify safe literal rendering, reload persistence, new-tab navigation to `/api/documents/{id}/content#page={n}`, validation errors preserving draft text, editing preserving `CreatedUtc`, project isolation, and confirmed deletion without touching PDFs or summaries.

- [x] T004 [P] [US1] Implement `src/LexScholar.Server/NotebookEndpoints.fs` (`GET /api/projects/{projectId:guid}/notes`, `GET /api/projects/{projectId:guid}/notes/{noteId:guid}`, `POST /api/projects/{projectId:guid}/notes` returning `201 Created` + `Location`, `PUT /api/projects/{projectId:guid}/notes/{noteId:guid}`, `DELETE /api/projects/{projectId:guid}/notes/{noteId:guid}` returning `204 No Content`, 256 KiB (`262_144` bytes) body cap on `POST`/`PUT`, `Cache-Control: no-store` on all note responses, `LibraryCoordination.Mutation` boundary on `POST`/`PUT`/`DELETE`, ignoring client-supplied `documentFileName`/`status`/`contentUrl`, returning `400 invalid_note` with exact contract `reason` codes and `404 project_not_found`/`note_not_found`, and never logging note titles, bodies, or citation labels), map in `src/LexScholar.Server/Endpoints.fs` and register in `src/LexScholar.Server/LexScholar.Server.fsproj`, and add HTTP contract, Host/Origin/CSRF security, body-cap, and `CapturingProvider` zero-content-log tests in `tests/LexScholar.Server.Tests/NotebookContractTests.fs` (registered in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`). ([evidence](evidence/t004-notebook-server.md))

- [x] T005 [P] [US1] Implement pure Elmish Notebook state machine in `src/LexScholar.Client/Notebook.fs` (active `ProjectId`, `ViewerOpen`, loaded `Notes`, selected `NoteId`, `Mode` `Reading | Creating | Editing`, `Draft` with `Title`/`Body`/`Citations` + citation builder fields `DocumentId`/`PageText`/`Label`, client-side validation preserving draft on error, request counter discarding stale async responses across rapid project switches, `Busy` guards, inline `ConfirmingDelete` state, clearing drafts/selection cleanly on `ActiveProjectChanged`, and `Refresh` preserving selected note while updating citation statuses after document removal/deletion or project refresh), add Brazilian Portuguese notebook copy in `src/LexScholar.Client/Texts.fs` and notebook validation/error messages in `src/LexScholar.Client/FailureTexts.fs`, register `Notebook.fs` in `src/LexScholar.Client/LexScholar.Client.fsproj`, and add fast Elmish state tests in `tests/LexScholar.Browser.Tests/NotebookStateTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`, covering CRUD drafts, citation builder validation, rapid-switch stale-response discard, refresh preserving selection, and delete confirmation). ([evidence](evidence/t005-notebook-client.md))

- [x] T006 [US1] Implement core Notebook UI in dedicated `src/LexScholar.Client/NotebookView.fs` (compiled after `FailureTexts.fs` and before `App.fs` in `src/LexScholar.Client/LexScholar.Client.fsproj`: `sidebar` **Caderno** section with note count and open button, `mainView` with project notes list, safe `NoteBlock` renderer using Bolero `text` only with zero `RawHtml`/`MarkupString`, `novalidate` create/edit title/body form, and inline delete confirmation), wire thin seam in `src/LexScholar.Client/App.fs` (`NotebookApi`, `State.Notebook`, `Msg.NotebookMsg`, `notebookCommand`, mutually exclusive main-area switching across Library / Google Docs / Document Summary / Notebook, automatic notebook refresh on project change, `Projects.Reload`, document removal, and completed library deletion, and calls to `NotebookView.sidebar` and `NotebookView.mainView`), add scoped styles in `src/LexScholar.Client/wwwroot/app.css`, and add core US1 Chromium and Firefox Playwright journeys in `tests/LexScholar.Browser.Tests/NotebookJourneyTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`, reusing shared `Ui.fs` helpers: create note with Markdown-friendly headings/lists/quotes + literal `<script>window.__xss=1</script>` canary, assert zero script execution and literal text rendering, assert reload persistence, edit preserving creation timestamp, and cancel then confirm note deletion). ([evidence](evidence/t006-notebook-ui.md))

- [x] T007 [US1] Complete PDF page citation picker and clickable citation rendering in `src/LexScholar.Client/NotebookView.fs` and `src/LexScholar.Client/wwwroot/app.css` (project-PDF `<select>` with page counts, page-number and optional label inputs, empty-project guidance when no PDFs are associated, clickable `_blank`/`noopener` `/api/documents/{id}/content#page={n}` links formatted with `Texts.pages`, and distinct `unassociated` vs. non-clickable `document_deleted` Portuguese badges), and add US1 citation and isolation Chromium and Firefox journeys in `tests/LexScholar.Browser.Tests/NotebookJourneyTests.fs` (reusing `Ui.fs` and `FakeChatService`: attach verified PDF page citation, verify invalid page/duplicate validation errors retain draft input, click citation opening a new browser tab targeting `/api/documents/{id}/content#page={n}` while preserving the workspace notebook view, verify cross-project note isolation, and assert zero requests to `FakeChatService`). ([evidence](evidence/t007-notebook-citations.md))

**Checkpoint**: User Story 1 (MVP) is complete and independently verifiable end-to-end in both Chromium and Firefox.

---

## Phase 4: User Story 2 - Export project notes and preserve citation clarity when sources change (Priority: P2)

**Goal**: Include all project notes and citations in `LibraryExport` ZIP archives (structured `manifest.json` + readable UTF-8 `notes/<projectId>/<noteId>.md`, keeping export gated on having at least one PDF in the library), and verify non-destructive behavior when cited PDFs are unassociated from a project or permanently deleted from the library.

**Independent Test**: Create notes citing project PDFs, unassociate one PDF and permanently delete another via F002 library deletion (keeping at least one PDF in the library for export), confirm deletion succeeds and notes remain editable with accurate citation status, export the library ZIP and verify `README.txt`, `manifest.json` `"notes"`, and `notes/<projectId>/<noteId>.md` entries (and confirm a zero-PDF workspace with notes still returns `409 empty_library`) in both contract tests and Chromium/Firefox journeys.

- [x] T008 [US2] Extend `src/LexScholar.Infrastructure/LibraryExportSnapshot.fs` (load `ProjectNotes` with fail-closed `ProjectNoteRepository.deserializeCitations` inside the single deferred WAL read transaction, and union note-owning `ProjectId`s into `Snapshot.Projects`) and `src/LexScholar.Infrastructure/LibraryExport.fs` (keep the existing `snapshot.Documents.IsEmpty -> Error EmptyLibrary` gate unchanged, emit additive `manifest.json` `"notes"` array sorted by `(projectId, createdUtc, id)` with resolved `citations[].status` and `pdfPath`, write UTF-8 no-BOM `notes/{projectId:D}/{noteId:D}.md` files using canonical UUID-only paths, and update `README.txt` to distinguish researcher-authored notes from AI-generated summaries), update root manifest field assertion in `tests/LexScholar.Server.Tests/LibraryExportContractTests.fs` (`["associations"; "documents"; "format"; "notes"; "projects"; "version"]`), and add snapshot/export tests in `tests/LexScholar.Infrastructure.Tests/LibraryExportNoteTests.fs` (registered in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`: WAL consistency while writer commits, unknown stored citation version fails export closed, zero-PDF workspace with notes still returns `EmptyLibrary`, notes with untrusted title characters produce UUID-only paths, available/unassociated/deleted citations serialize accurately). ([evidence](evidence/t008-notebook-export.md))

- [x] T009 [US2] Add end-to-end lifecycle and export contract tests in `tests/LexScholar.Server.Tests/NotebookLifecycleExportTests.fs` (registered in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`): (1) removing a cited PDF from a project transitions the citation to `unassociated` with `contentUrl` preserved and allows subsequent note text edits, (2) permanently deleting a cited PDF via F002 `LibraryDeletion` succeeds without FK errors, keeps the note intact, transitions the citation to `document_deleted` with `contentUrl = null` and snapshotted `documentFileName`, rejects adding new citations to pending/deleted documents while allowing note text edits that retain the historical citation, (3) deleting a project cascades its `ProjectNotes` cleanly leaving zero orphans, and (4) `POST /api/library/export` includes project notes + note-owning projects in `manifest.json` and `notes/<projectId>/<noteId>.md` when at least one PDF exists in the library, excludes projects with neither docs nor notes, and still returns `409 empty_library` when zero PDFs exist even if project notes are present. ([evidence](evidence/t009-notebook-lifecycle.md))

- [x] T010 [US2] Update Brazilian Portuguese export description copy in `src/LexScholar.Client/Texts.fs` (`exportContents` and `emptyExport` reflecting inclusion of project notes alongside PDFs and summaries), update the exact copy assertion in `tests/LexScholar.Browser.Tests/LibraryExportJourneyTests.fs`, and add a US2 Chromium & Firefox journey in `tests/LexScholar.Browser.Tests/NotebookJourneyTests.fs` verifying: (1) unassociating a cited PDF displays the Portuguese `"Removido deste projeto (disponível na biblioteca)"` indicator while keeping the citation clickable and the note editable, (2) permanently deleting a cited PDF from the library completes cleanly, renders the citation non-clickable with preserved filename/page and `"Documento excluído da biblioteca"`, and still allows editing and saving the note, and (3) clicking **Exportar biblioteca** downloads a valid `lexscholar-library.zip` containing `manifest.json` `"notes"` and `notes/<projectId>/<noteId>.md` matching both active and deleted citations. ([evidence](evidence/t010-notebook-export-ui.md))

**Checkpoint**: Both User Story 1 and User Story 2 are complete, independently verified, and CI-green.

---

## Phase 5: Polish & Cross-Cutting Concerns

**Purpose**: Documentation reconciliation and final quickstart verification.

- [x] T011 Reconcile `docs/local-workspace.md`, `docs/specification-index.md`, `docs/agents/codebase.md`, and `AGENTS.md` (if release branch pointer changes), documenting `ProjectNotes` SQLite storage, `Notebook*` modules/routes, dedicated `NotebookView.fs` UI seam, citation status lifecycle on document removal/deletion, and `LibraryExport` ZIP `notes/` + `manifest.json` `"notes"` format; record final quickstart validation evidence against `specs/010-notebook/quickstart.md` in `specs/010-notebook/evidence/t011-docs-quickstart.md`. ([evidence](evidence/t011-docs-quickstart.md))

---

## Dependencies & Execution Order

### Phase Dependencies

- **Foundational (`T001` → `T002` → `T003`)**: `T001` (Domain `Notebook.fs`) → `T002` (Application `Notebook.fs`) → `T003` (SQLite `ProjectNotes` migration, `WorkspaceDb`, `ProjectNoteRepository`, migration test updates).
- **User Story 1 (`T004`, `T005` → `T006` → `T007`)**:
  - `T004` (Server `NotebookEndpoints.fs` + contract/security tests) and `T005` (Client pure Elmish `Notebook.fs` + `Texts.fs`/`FailureTexts.fs` + state tests) have strictly disjoint file lists and can run in parallel `[P]` after `T003`.
  - `T006` (Core `NotebookView.fs` CRUD/safe rendering + thin `App.fs` seam + `app.css` + US1 CRUD/XSS/delete-confirm Chromium/Firefox journeys) depends on `T004` and `T005`.
  - `T007` (PDF citation picker + clickable new-tab citations in `NotebookView.fs` + US1 citation/validation/isolation Chromium/Firefox journeys) depends on `T006`.
- **User Story 2 (`T008` → `T009` → `T010`)**:
  - `T008` (`LibraryExportSnapshot` + `LibraryExport` + `LibraryExportNoteTests` + `LibraryExportContractTests` root-fields update) depends on `T003` (sequenced after US1 MVP in default execution order, though code-independent of `T004`–`T007`).
  - `T009` (Server lifecycle + deletion/unassociation/cascade + export contract tests) depends on `T004` and `T008`.
  - `T010` (Portuguese export copy update + `LibraryExportJourneyTests` assertion update + US2 Chromium/Firefox Playwright journey) depends on `T007`, `T008`, and `T009`.
- **Polish (`T011`)**: Depends on `T001`–`T010`; docs-only PR exercising the fast CI path.

### Dependency DAG

```text
T001 (Domain Notebook.fs + safe block parser)
 └── T002 (Application Notebook.fs workflows + citation resolution)
      └── T003 (SQLite ProjectNotes migration + ProjectNoteRepository + migration tests)
            ├── T004 [P] [US1] (Server NotebookEndpoints + security/log-canary contract tests)
            ├── T005 [P] [US1] (Client Notebook.fs Elmish state + Texts/FailureTexts + state tests)
            │     └── T006 [US1] (NotebookView.fs core CRUD + thin App.fs seam + US1 CRUD/XSS journeys)  [also depends on T004]
            │           └── T007 [US1] (NotebookView.fs PDF citation picker/links + US1 citation/isolation journeys)
            └── T008 [US2] (LibraryExportSnapshot + LibraryExport notes/manifest + tests)
                  └── T009 [US2] (Server unassociation/deletion/cascade + export contract tests)  [also depends on T004]
                        └── T010 [US2] (Export copy + US2 Chromium/Firefox Playwright journey)  [also depends on T007]
                              └── T011 (Docs reconciliation + quickstart evidence)
```

## Implementation Strategy

- **MVP First (`T001`–`T007`)**: Delivers full User Story 1 (local project notes CRUD, safe structured Markdown-friendly rendering with zero raw HTML injection, verified clickable PDF page citations opening in a new tab, confirmed deletion, and thin `NotebookView.fs` seam).
- **Incremental US2 (`T008`–`T010`)**: Adds WAL-consistent `LibraryExport` ZIP integration (`manifest.json` `"notes"` + `notes/{projectId}/{noteId}.md`, preserving the `>= 1 PDF` export gate) and full end-to-end verification of source removal, library deletion resilience, and project cascade.
- **Per-PR CI discipline**: Every task branches from and targets `release/0.8.0`, builds with `-warnaserror`, passes `scripts/check.sh <Txxx>`, dual-lane CI (`linux-x64` + `macos-arm64`), and `scripts/gpt-review.sh <pr> --post` before squash-merging.
