# Implementation Plan: Project Notebook (F010)

**Branch**: `010-notebook` (planned for `release/0.8.0`) | **Date**: 2026-12-09 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `/specs/010-notebook/spec.md` and Owner-Approved Scope (A3, 2026-12-09).

## Summary

Add a local, project-scoped researcher **Caderno** (Notebook) to LexScholar with verified clickable PDF page citations and full `LibraryExport` ZIP integration, completely independent of F008 and with zero new NuGet packages:
- Researchers create, read, edit, and confirm-delete plain-text / Markdown-friendly notes scoped to the active research project, stored locally in SQLite (`ProjectNotes` table with `ON DELETE CASCADE` to `ResearchProjects`).
- Note bodies render safely via a pure, zero-dependency structured block parser (`Heading 1..3`, `BulletList`, `Quote`, `Paragraph`) emitted strictly through Bolero `text` nodes — zero raw HTML injection.
- Citations bind to project PDFs with verified 1-based page bounds (`1..PageCount`), snapshot `OriginalFileName` at save time, open `/api/documents/{id}/content#page={n}` in a new tab (`_blank`/`noopener`, matching F006 ergonomics), and degrade gracefully when a cited PDF is removed from the project (`unassociated`) or permanently deleted from the library (`document_deleted`, non-clickable with preserved filename/page, without blocking F002 deletion or blocking future text edits to the note).
- `LibraryExport` ZIP archives include all project notes in a single WAL-consistent snapshot (`manifest.json` additive `"notes"` array + UTF-8 `notes/{projectId:D}/{noteId:D}.md` files using safe UUID-only paths) while keeping the existing `>= 1` PDF library export gate (`409 empty_library` when zero PDFs exist).
- Client UI rendering lives in a dedicated `src/LexScholar.Client/NotebookView.fs` module alongside pure Elmish state in `src/LexScholar.Client/Notebook.fs`, keeping `src/LexScholar.Client/App.fs` changes minimal.

## Technical Context

**Language/Version**: F# on .NET 10 (`global.json` pinned SDK)

**Primary Dependencies**: Existing repo dependencies only (ASP.NET Core, Bolero/Elmish WebAssembly, EF Core SQLite, .NET BCL `System.Text.Json` / `System.IO.Compression`). **Zero new NuGet packages.**

**Storage**:
- SQLite (`workspace.sqlite`): new `ProjectNotes` table (`Id` PK, `ProjectId` FK `ON DELETE CASCADE` to `ResearchProjects`, `Title`, `Body`, `Citations` JSON `version: 1`, `CreatedUtc`, `UpdatedUtc`, index on `(ProjectId, UpdatedUtc, Id)`). No FK to `LibraryDocuments`/`ProjectDocuments`.
- Included in `LibraryExport` ZIP archives via `LibraryExportSnapshot` and `LibraryExport`.

**Testing**: xUnit v3 (`Domain.Tests`, `Application.Tests`, `Infrastructure.Tests`, `Server.Tests`, `Browser.Tests` Elmish `*StateTests.fs` + Playwright Chromium/Firefox `*JourneyTests.fs` using shared `Ui.fs`).

**Target Platform**: Linux (x86-64) and macOS (Apple Silicon / ARM64) with Chromium and Firefox.

**Project Type**: Local single-researcher ASP.NET Core + Bolero WebAssembly web application.

**Performance Goals**: Local note CRUD and rendering complete synchronously within local SQLite latency; request bodies capped at 256 KiB (`Title <= 200`, `Body <= 100_000`, `<= 50` citations per note).

**Constraints**:
- Loopback-only binding (`127.0.0.1`), Host/Origin + antiforgery (`X-CSRF-TOKEN`) on all `POST`/`PUT`/`DELETE` routes, `Cache-Control: no-store` on all note responses.
- Zero raw HTML injection (`RawHtml` / `MarkupString` forbidden for note content).
- Zero note content (`title`, `body`, `label`) written to host logs or sent to any AI summary provider or external network.
- Completely independent of F008 (and F007 / F013): zero cross-feature coupling.
- Migration ordering awareness: `ProjectNotes` migration timestamp must be strictly after the latest migration on `release/0.8.0` when implemented, and migration list/count assertions in `DocumentSchemaTests.fs`, `WorkspaceDbTests.fs`, and `WorkspaceStartupTests.fs` must be updated in the migration slice.

**Scale/Scope**: Single researcher, 2 user stories (US1 P1 local CRUD + safe rendering + verified clickable PDF citations; US2 P2 `LibraryExport` ZIP integration + non-destructive source removal/deletion handling), 11 vertical-slice tasks (`T001`–`T011`).

## Constitution Check

*GATE: Checked pre-design and re-verified post-design.*

| Principle | Assessment | Design Enforcement |
|---|---|---|
| **I. Academic Integrity & Verifiable Evidence** | PASS | Citations validate document membership and `1..PageCount` bounds on save, snapshot the original filename, open the exact PDF page in a new tab, and disclose clearly when a cited source was removed from the project or deleted from the library (never fabricating links or silently dropping provenance). Researcher notes are explicitly distinguished from AI-generated summaries in UI and ZIP exports. |
| **II. Privacy & User Control** | PASS | 100% local SQLite storage with zero external network calls or AI transmission; full create/read/edit/confirmed-delete controls; full inclusion in `LibraryExport` ZIP archives (while preserving the existing `>= 1 PDF` library export gate per owner decision); cascade cleanup on project deletion; zero note content in host logs. |
| **III. Human Oversight** | PASS | Notes are purely researcher-authored with zero AI generation, auto-editing, or silent alteration. |
| **IV. Testability & Reproducibility** | PASS | Every requirement maps to deterministic automated tests across Domain, Application, Infrastructure, Server, Elmish state, and Chromium/Firefox Playwright journeys, plus explicit verification of deleted/unassociated sources and unknown schema versions. |
| **V. Simplicity & Incremental Development** | PASS | Zero new NuGet packages, single `ProjectNotes` table matching `DocumentSummaries`'s versioned-JSON idiom, thin `NotebookView.fs` seam keeping `App.fs` clean, 11 vertical-slice tasks within the 10–15 task budget, zero scope creep (no tags, WYSIWYG, global search, or sync). |
| **VI. Requirements & Implementation Decisions** | PASS | `spec.md` stays strictly technology-agnostic; all technology choices, schema tradeoffs, and alternatives are recorded in `research.md`. |

## Project Structure

### Documentation (this feature)

```text
specs/010-notebook/
├── spec.md                     # Technology-agnostic requirements (US1 P1, US2 P2)
├── plan.md                     # This implementation plan
├── research.md                 # Design decisions & alternatives (Constitution VI)
├── data-model.md               # ProjectNotes SQLite schema, citation rules, bounds
├── quickstart.md               # End-to-end validation guide
├── contracts/
│   └── notebook-api.md         # HTTP routes, validation codes, LibraryExport additions
├── checklists/
│   └── requirements.md         # Spec quality checklist (16/16 complete)
├── tasks.md                    # 11 dependency-ordered vertical-slice tasks
└── evidence/                   # Per-task verification records (created during implementation)
```

### Source Code (repository root)

```text
src/
├── LexScholar.Domain/
│   └── Notebook.fs                         # Validation rules, NoteBlock parser, CitationStatus, ContentUrl
├── LexScholar.Application/
│   └── Notebook.fs                         # Store capability record & list/get/create/update/delete workflows
├── LexScholar.Infrastructure/
│   ├── WorkspaceDb.fs                      # ProjectNoteRow + OnModelCreating mapping
│   ├── Migrations/
│   │   ├── ProjectNotes.fs                 # ProjectNotes migration (ON DELETE CASCADE to ResearchProjects)
│   │   └── WorkspaceDbModelSnapshot.fs     # Updated EF model snapshot
│   ├── ProjectNoteRepository.fs            # SQLite CRUD + version:1 fail-closed citation JSON codec
│   ├── LibraryExportSnapshot.fs            # Snapshot ProjectNotes + expand projectIds with note owners
│   └── LibraryExport.fs                    # Additive manifest.json "notes", notes/{projectId}/{noteId}.md, README.txt
├── LexScholar.Server/
│   ├── NotebookEndpoints.fs                # /api/projects/{projectId:guid}/notes* routes under LibraryCoordination.Mutation
│   └── Endpoints.fs                        # Map NotebookEndpoints
└── LexScholar.Client/
    ├── Notebook.fs                         # Pure Elmish state machine (list, draft, citations, delete confirm)
    ├── Texts.fs                            # Brazilian Portuguese notebook strings & updated export description
    ├── FailureTexts.fs                     # Brazilian Portuguese notebook validation/error mapping
    ├── NotebookView.fs                     # Dedicated Bolero view module (sidebar + mainView, zero RawHtml)
    ├── App.fs                              # Thin seam: NotebookApi, state/msg/cmd wiring, 2 NotebookView calls
    └── wwwroot/app.css                     # Scoped notebook & citation badge styles

tests/
├── LexScholar.Domain.Tests/NotebookDomainTests.fs
├── LexScholar.Application.Tests/NotebookWorkflowTests.fs
├── LexScholar.Infrastructure.Tests/
│   ├── ProjectNoteRepositoryTests.fs
│   ├── LibraryExportNoteTests.fs
│   ├── DocumentSchemaTests.fs              # Updated migration list & count
│   └── WorkspaceDbTests.fs                 # Updated currentMigrations list
├── LexScholar.Server.Tests/
│   ├── WorkspaceStartupTests.fs            # Updated currentMigrations list
│   ├── LibraryExportContractTests.fs       # Updated manifest root fields list (+ "notes")
│   ├── NotebookContractTests.fs            # US1 CRUD, validation, Host/Origin/CSRF, log canary
│   └── NotebookLifecycleExportTests.fs     # US2 unassociation, library deletion, project cascade, ZIP export
└── LexScholar.Browser.Tests/
    ├── NotebookStateTests.fs               # Pure Elmish state machine tests
    ├── NotebookJourneyTests.fs             # Chromium & Firefox US1 + US2 journeys (shared Ui.fs)
    └── LibraryExportJourneyTests.fs        # Updated Texts.exportContents assertion
```

**Structure Decision**: Follows LexScholar's existing 5-project functional-first architecture (`Domain <- Application <- Infrastructure <- Server`, `Client -> Domain`), extracting `NotebookView.fs` so `App.fs` stays clean and decoupled from F008.

## Complexity Tracking

No Constitution violations. All design decisions stay within the simplest cohesive implementation satisfying F010's approved scope.
