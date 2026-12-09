# Implementation Plan: Large PDFs & Local Retrieval (F008)

**Branch**: `008-large-pdfs-local-retrieval` (release branch `release/0.7.0`) | **Date**: 2026-12-09 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `/specs/008-large-pdfs-local-retrieval/spec.md`, owner-approved scope (A2, 2026-12-09), and discovery spike `/docs/discovery/s002-synthetic/README.md` (`$16h`).

## Summary

Add local per-page full-text indexing & retrieval and bounded page-subset summarization for large (>100-page) PDFs without adding any new NuGet packages:
- **SQLite FTS5 per-page index (`workspace.sqlite`)**: new `DocumentIndexStates`, `DocumentPages`, and external-content `DocumentPagesFts` (`tokenize='unicode61 remove_diacritics 2'`) synchronized by SQLite triggers and `ON DELETE CASCADE` to `LibraryDocuments`. Excluded from F002 `LibraryExport` ZIP archives because the index is 100% locally rebuildable from the already-exported original PDFs.
- **Background indexing + startup backfill + deletion fencing**: single-worker `RetrievalIndexer` (created in `Endpoints.fs`, started on `app.Lifetime.ApplicationStarted`, and drained synchronously on `app.Lifetime.ApplicationStopping`) indexes new PDFs after import, backfills pre-existing unindexed PDFs at startup without blocking Kestrel startup, awaits clean worker exit on shutdown, fences documents immediately on confirmed library deletion admission, and rechecks deletion status under `LibraryCoordination.Mutation` before committing.
- **Safe local search with jump-to-page & image-only flagging**: `GET /api/retrieval/search` (`library | project | document`), `GET /api/retrieval/status`, `GET /api/documents/{documentId}/index`, and `POST /api/retrieval/reindex`. Queries are parsed safely in `LexScholar.Domain/Retrieval.fs` (exact quoted phrases, diacritic-insensitive terms, optional trailing `*` prefix, zero FTS5 syntax crashes). Snippets use non-printable control sentinels converted to structured `SnippetSegment list` for XSS-free Bolero `<mark>` rendering, with `_blank`/`noopener` jump links to `/api/documents/{id}/content#page={N}` and explicit Portuguese image-only / no-OCR disclosures.
- **Bounded page-subset summarization (>100-page PDFs)**: optional `selectedPages` (`1..100` unique 1-based physical pages) on `POST .../summary` and `POST .../summary/regenerate`. Uses `PdfText.extractSelectedPages` over `VerifiedDocumentContent.openRead` preserving true physical page numbers through `Summarize.summarizeWithInstruction`, verified citation filtering, F013 off-machine confirmation, Brazilian Portuguese output, and `DocumentSummaries` v1 + `LibraryExport` v1 compatibility. Bare whole-document requests over 100 pages remain `422 too_many_pages`.
- **F011-ready Application port & thin UI split**: `LexScholar.Application/Retrieval.fs` defines `Retrieval.Store` (including `GetPageTexts`) and pure workflows so F011 (project-wide grounded Q&A) can reuse it directly. New client UI lives in dedicated `src/LexScholar.Client/RetrievalView.fs` + `Retrieval.fs` so `App.fs` stays thin.

## Technical Context

**Language/Version**: F# on .NET 10 (`global.json` pinned SDK)

**Primary Dependencies**: Existing repository packages ONLY (ASP.NET Core, Bolero/Elmish WebAssembly, `Microsoft.EntityFrameworkCore.Sqlite 10.0.14` / `SQLitePCLRaw.lib.e_sqlite3 2.1.13`, `PdfPig 0.1.16`). **Zero new NuGet packages.** Both `linux-x64` (`libe_sqlite3.so`) and `osx-arm64` (`libe_sqlite3.dylib`) native binaries in the existing package cache were verified to include `ENABLE_FTS5`, `unicode61`, and `remove_diacritics=2`.

**Storage**:
- SQLite (`workspace.sqlite`): new migration `20261209000000_DocumentRetrievalIndex` adding `DocumentIndexStates`, `DocumentPages`, external-content `DocumentPagesFts`, and sync triggers (`TR_DocumentPages_AI`, `TR_DocumentPages_AD`, `TR_DocumentPages_AU`).
- No new files outside `workspace.sqlite`; no changes to `DocumentSummaries` JSON `version: 1` or `LibraryExport` ZIP `version: 1`.

**Testing**: xUnit v3 across `Domain.Tests`, `Application.Tests`, `Infrastructure.Tests`, `Server.Tests`, and `Browser.Tests` (fast Elmish `*StateTests.fs` + Playwright Chromium/Firefox `*JourneyTests.fs` using `Ui.fs`). Deterministic `RetrievalIndexer.WaitForIdle()` / `WaitForDocument()` handshakes replace all sleeps/polling.

**Target Platform**: Linux (x86-64) and macOS (Apple Silicon / ARM64) with Chromium and Firefox.

**Project Type**: Local single-researcher ASP.NET Core + Bolero WebAssembly web application.

**Performance Goals**: Local FTS5 search over indexed pages responds in milliseconds; background single-worker indexing processes PDFs up to `ImportLimits.MaxPages` (2,000 pages) without blocking startup, imports, or exports; selected-page extraction reads only the requested `<= 100` pages via PdfPig random access.

**Constraints**:
- Loopback-only binding (`127.0.0.1`), Host/Origin + antiforgery (`X-CSRF-TOKEN`) on all unsafe routes (`POST /api/retrieval/reindex`, `POST .../summary`, `POST .../summary/regenerate`).
- Zero external network calls during indexing, backfill, reindexing, or searching.
- Zero PDF page text, search queries, or search snippets written to host logs.
- Zero leaked index rows after F002 permanent deletion (`ON DELETE CASCADE` + FTS5 triggers + deletion fencing + pending-deletion read filter).
- Zero new NuGet packages.

**Scale/Scope**: Single researcher, PDFs up to configured import limit (`2,000` pages / `100 MB` default), `<= 100` selected pages per summary send, 2 user stories (US1 P1 local search + image-only flagging; US2 P2 >100-page selected-page summarization), 12 vertical-slice tasks (`T001`–`T012`).

## Constitution Check

*GATE: Checked pre-design and re-verified post-design.*

| Principle | Assessment | Design Enforcement |
|---|---|---|
| **I. Academic Integrity & Verifiable Evidence** | PASS | Every search hit cites exact 1-based physical page numbers with clickable jump links (`#page=N`). Image-only/unreadable pages (no OCR) are explicitly counted and disclosed in search coverage and page selection. Selected-page summaries preserve true physical page numbers through `Summarize.summarizeWithInstruction`, omit unverified citations, and explicitly disclose partial document coverage (`X de Y páginas`). |
| **II. Privacy & User Control** | PASS | Indexing and search are 100% local with zero external calls and zero text logging. Permanent deletion fences active indexing, excludes pending deletions immediately, and removes `DocumentIndexStates`, `DocumentPages`, and `DocumentPagesFts` atomically via `ON DELETE CASCADE` + triggers. Selected-page summaries preserve F013 off-machine confirmation (disclosing selected page count) and local zero-consent mode. Export excludes rebuildable index tables while exporting all original PDFs and saved partial summaries (documented transparently in `docs/local-workspace.md`). |
| **III. Human Oversight** | PASS | Search excerpts jump directly to source PDF pages for researcher verification; summaries of selected pages retain `Gerado para sua revisão. Não verificado.`, clickable citations, non-destructive regeneration, and explicit partial-coverage disclosure. |
| **IV. Testability & Reproducibility** | PASS | Pure domain query/range parsers, deterministic `RetrievalIndexer` handshakes (`WaitForIdle`/`WaitForDocument`), SQLite FTS5 `integrity-check` + cascade tests, contract tests, Elmish state tests, and Chromium/Firefox browser journeys verify every acceptance scenario without sleeps or flakes. |
| **V. Simplicity & Incremental Development** | PASS | Zero new NuGet packages, zero changes to `DocumentSummaries` v1 or `LibraryExport` v1, external-content FTS5 inside existing `workspace.sqlite`, thin `RetrievalView.fs` module keeping `App.fs` uncluttered, and 12 focused vertical-slice tasks within the 10–15 task budget. |
| **VI. Requirements & Implementation Decisions** | PASS | `spec.md` stays strictly technology-agnostic; all technical decisions, native SQLite FTS5 verification, and alternatives/tradeoffs are recorded in `research.md`. |

## Project Structure

### Documentation (this feature)

```text
specs/008-large-pdfs-local-retrieval/
├── spec.md                       # Technology-agnostic requirements (US1 P1, US2 P2)
├── plan.md                       # This implementation plan
├── research.md                   # FTS5 verification, lifecycle, export policy, F011 port decisions
├── data-model.md                 # SQLite schema, FTS5 triggers, domain types, state transitions
├── quickstart.md                 # End-to-end validation guide
├── contracts/
│   └── retrieval-api.md          # HTTP API contracts for local search & >100-page summary subsets
├── checklists/
│   └── requirements.md           # Spec quality checklist (16/16 complete)
├── tasks.md                      # 12 dependency-ordered vertical-slice tasks
└── evidence/                     # Per-task verification records
```

### Source Code (repository root)

```text
src/
├── LexScholar.Domain/
│   └── Retrieval.fs                         # RetrievalScope, ParsedQuery, RetrievalQuery.parse, SnippetSegment,
│                                            # RetrievedPassage, DocumentIndexInfo, ScopeIndexCoverage,
│                                            # RetrievalPage, IndexedPageContent, PageSelection
├── LexScholar.Application/
│   ├── Retrieval.fs                         # F011-ready Retrieval.Store port & search/index/loadPassages workflows
│   └── RetrievalIndexer.fs                  # Single-worker background indexer, backfill, deletion fencing, test handshakes
├── LexScholar.Infrastructure/
│   ├── WorkspaceDb.fs                       # DocumentIndexStateRow, DocumentPageRow + model configuration
│   ├── Migrations/
│   │   ├── DocumentRetrievalIndex.fs        # 20261209000000_DocumentRetrievalIndex (tables, FTS5, triggers)
│   │   └── WorkspaceDbModelSnapshot.fs      # Updated EF snapshot
│   ├── PdfText.fs                           # Add extractAllPages & extractSelectedPages / extractSelectedPagesWith
│   ├── RetrievalRepository.fs               # SQLite FTS5 search, BM25/snippets, coverage, GetPageTexts, upsert/status
│   └── LibraryDeletionRepository.fs         # Update metadataAbsent to assert DocumentIndexStates & DocumentPages absence
├── LexScholar.Server/
│   ├── RetrievalEndpoints.fs                # GET /api/retrieval/search, /status, /documents/{id}/index, POST /reindex + IndexExtraction seam
│   ├── SummaryEndpoints.fs                  # Optional selectedPages validation & subset extraction (preserving existing PageExtraction seam)
│   ├── LibraryEndpoints.fs                  # Enqueue newly imported documents to RetrievalIndexer
│   ├── LibraryDeletionEndpoints.fs          # Fence RetrievalIndexer on confirmed deletion admission
│   └── Endpoints.fs                         # Create/publish RetrievalIndexer, wire ApplicationStarted/Stopping hooks, map RetrievalEndpoints
└── LexScholar.Client/
    ├── Retrieval.fs                         # Pure Elmish state machine (search, scope, coverage, doc index, page selection)
    ├── RetrievalView.fs                     # Dedicated Bolero view module (search workspace + in-document page selector)
    ├── Summary.fs                           # Support SelectedPages on Send / SendWithInstruction / RegenerateSummary
    ├── SummaryStatus.fs                     # Serialize selectedPages + parse InvalidPageSelection / selectedPageCount
    ├── Texts.fs                             # Brazilian Portuguese search, no-OCR/unreadable & partial-summary copy
    ├── FailureTexts.fs                      # Portuguese retrieval & invalid_page_selection error mappings
    ├── App.fs                               # Thin wiring: RetrievalApi, top-bar Buscar toggle, delegate to RetrievalView
    └── wwwroot/app.css                      # Minimal search results, highlight mark, coverage notice & page-selector styles

tests/
├── LexScholar.Domain.Tests/RetrievalDomainTests.fs
├── LexScholar.Application.Tests/RetrievalTests.fs
├── LexScholar.Infrastructure.Tests/
│   ├── DocumentRetrievalSchemaTests.fs      # FTS5 DDL, triggers, ON DELETE CASCADE, integrity-check
│   ├── RetrievalRepositoryTests.fs          # Diacritics, phrases, prefix, scopes, pagination, coverage, GetPageTexts
│   ├── PdfTextTests.fs                      # Extend with extractAllPages & extractSelectedPages (>100 pages)
│   ├── DocumentSchemaTests.fs               # Update migration list & count (6L -> 7L)
│   └── WorkspaceDbTests.fs                  # Update currentMigrations list
├── LexScholar.Server.Tests/
│   ├── WorkspaceStartupTests.fs             # Update currentMigrations list
│   ├── TestHarness.fs                       # RetrievalIndexer handshake helper (+ optional extraction seam)
│   ├── RetrievalContractTests.fs            # US1 HTTP contracts, security, backfill, deletion fencing
│   ├── LargePdfSummaryContractTests.fs      # US2 >100-page selectedPages summary/regeneration/consent/export contracts
│   └── RetrievalHygieneTests.fs             # Mid-indexing deletion race, export zero-duplication, log canary, F011 port check
└── LexScholar.Browser.Tests/
    ├── RetrievalStateTests.fs               # Pure Elmish state tests for Retrieval.fs
    ├── SummaryStateTests.fs                 # Extend with SelectedPages & regeneration default state tests
    ├── RetrievalJourneyTests.fs             # US1 Chromium & Firefox journeys (search, jump-to-page, image-only, deletion)
    └── LargePdfSummaryJourneyTests.fs       # US2 Chromium & Firefox journeys (>100-page search -> select -> summarize -> regen)
```

**Structure Decision**: Follows LexScholar's existing 5-project functional-first architecture (`Domain <- Application <- Infrastructure <- Server`, `Client -> Domain`) with zero new projects or NuGet packages, introducing `RetrievalView.fs` to prevent `App.fs` bloat.

## Complexity Tracking

No Constitution violations. All design choices represent the smallest coherent increment satisfying F008's owner-approved scope while leaving a clean reusable `Retrieval.Store` seam for F011.
