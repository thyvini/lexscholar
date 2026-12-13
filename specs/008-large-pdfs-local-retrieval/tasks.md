---

description: "Dependency-ordered vertical-slice task list for F008 — Large PDFs & Local Retrieval"
---

# Tasks: Large PDFs & Local Retrieval (F008)

**Input**: Design documents from `specs/008-large-pdfs-local-retrieval/`

**Prerequisites**: [plan.md](plan.md), [spec.md](spec.md), [research.md](research.md), [data-model.md](data-model.md), [contracts/retrieval-api.md](contracts/retrieval-api.md), [quickstart.md](quickstart.md)

**Tests**: Test-first (RED → GREEN) per `AGENTS.md`. Every task delivers one cohesive vertical slice with tests tagged `Trait("Task", "Txxx")` so every PR builds with `-warnaserror` and passes full dual-lane CI (`linux-x64` + `macos-arm64`) with zero skips.

**Organization**: Foundational domain rules, F011-ready application retrieval port + background indexer, SQLite FTS5 migration (including existing migration-count test updates), and repository/PDF subset extraction (`T001`–`T004`); then User Story 1 MVP (`T005`–`T007`: local per-page indexing, FTS5 search endpoints, modular `RetrievalView.fs`, and Chromium/Firefox search/jump/image-only/deletion journeys); then User Story 2 (`T008`–`T010`: >100-page selected-page summarization & regeneration backend, client state/view controls, and Chromium/Firefox journeys); and finally Hygiene/F011 Port Verification & Documentation Reconciliation (`T011`–`T012`).

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (strictly disjoint file lists including `.fsproj` files, no incomplete dependencies)
- **[Story]**: Maps to user stories in `spec.md` (`[US1]`, `[US2]`)

---

## Phase 1 & 2: Foundational (Blocking Prerequisites)

**Purpose**: Pure domain query & page-selection rules, F011-ready Application retrieval port & single-worker background indexer, SQLite FTS5 schema migration with cascade triggers, and SQLite/PdfPig adapters (all additive — zero breakage to existing workflows).

- [x] T001 Implement pure retrieval & page-selection domain types and validation in `src/LexScholar.Domain/Retrieval.fs` (registered in `src/LexScholar.Domain/LexScholar.Domain.fsproj` after `Summaries.fs`): `RetrievalScope` (`Library | Project of Guid | Document of Guid`), `QueryClause` (`Term | Prefix | Phrase`), `ParsedQuery`, `QueryError`, `RetrievalQuery.parse` (rejecting blank queries, queries `> 500` trimmed chars, queries with no searchable Unicode letter/digit terms, or `> 20` clauses; extracting `"quoted phrases"`, plain terms, and optional trailing `*` prefix for tokens with `>= 2` alphanumeric chars; safely wrapping every clause in double quotes for SQLite FTS5 so punctuation like `art. 5º`, `14.133/2021`, unmatched quotes, and words like `not`/`or`/`near` never cause FTS5 syntax errors), `SnippetSegment` (`{ Text; IsMatch }`), `RetrievedPassage`, `IndexStatus` (`Pending | Indexed | Failed of errorCode`), `DocumentIndexInfo`, `ScopeIndexCoverage`, `RetrievalPage`, `IndexedPageContent`, and `PageSelection` (`maximumPages = 100`, `PageSelectionError`, `validate` rejecting empty lists, pages `< 1` or `> totalPages`, and `> 100` unique pages after deduplicating and sorting ascending; `parseRangeExpression` parsing comma/semicolon-separated numbers and inclusive ranges such as `"1-25, 42, 105-120"`, rejecting malformed tokens and inverted ranges like `"20-10"`); add unit tests in `tests/LexScholar.Domain.Tests/RetrievalDomainTests.fs` (registered in `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`). ([evidence](evidence/t001-retrieval-domain.md))

- [x] T002 Implement the F011-ready retrieval application port & workflows in `src/LexScholar.Application/Retrieval.fs` and single-worker background indexer in `src/LexScholar.Application/RetrievalIndexer.fs` (registered in `src/LexScholar.Application/LexScholar.Application.fsproj` after `LibraryControls.fs`):
  - `Retrieval.Store` capability record (`ProjectExists`, `DocumentExists`, `Search`, `GetDocumentIndex`, `GetScopeCoverage`, `GetPageTexts: (Guid * int) list -> IndexedPageContent list`) and pure workflows `Retrieval.search` (validating query, bounding `limit` `1..100` default `20` and `offset` `0..10_000` default `0`, verifying `ProjectExists`/`DocumentExists`), `Retrieval.documentIndex`, `Retrieval.scopeCoverage`, and `Retrieval.loadPassages` (deduplicating `(DocumentId, PageNumber)` pairs for F011 grounded Q&A reuse).
  - `RetrievalIndexer` single-worker host coordinator taking capability functions (`ExtractAllPages`, `SaveIndexedPages`, `MarkFailed`, `ListPendingOrMissing`, `IsPendingDeletion`), providing `Start(stoppingToken)`, `StopAsync() : Task` (cancelling and awaiting clean worker exit before host/workspace disposal), `Enqueue(documentId)`, `EnqueueMany(documentIds)`, `FenceDocuments(documentIds)` (cancelling any active extraction and skipping queued work for deleted documents), and deterministic `WaitForIdle()` / `WaitForDocument(documentId)` test handshakes with zero PDF content logging.
  - Add unit tests in `tests/LexScholar.Application.Tests/RetrievalTests.fs` (registered in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`). ([evidence](evidence/t002-retrieval-app.md))

- [x] T003 Add SQLite FTS5 migration `src/LexScholar.Infrastructure/Migrations/DocumentRetrievalIndex.fs` (`Migration("20261209000000_DocumentRetrievalIndex")`) creating:
  - `DocumentIndexStates` (`DocumentId TEXT NOT NULL PRIMARY KEY` FK to `LibraryDocuments(Id) ON DELETE CASCADE`, `Status TEXT NOT NULL CHECK (Status IN ('pending', 'indexed', 'failed'))`, `IndexedPageCount >= 0`, `ReadablePageCount >= 0`, `UnreadablePageCount >= 0`, `CHECK (IndexedPageCount = ReadablePageCount + UnreadablePageCount)`, `IndexVersion >= 1`, `UpdatedUtc TEXT NOT NULL`, `ErrorCode TEXT NULL CHECK (ErrorCode IS NULL OR ErrorCode IN ('document_unavailable', 'extraction_failed'))`, `CHECK ((Status = 'failed' AND ErrorCode IS NOT NULL) OR (Status <> 'failed' AND ErrorCode IS NULL))`),
  - `DocumentPages` (`Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT`, `DocumentId TEXT NOT NULL` FK to `LibraryDocuments(Id) ON DELETE CASCADE`, `PageNumber >= 1`, `IsReadable IN (0, 1)`, `CharCount >= 0`, `Text TEXT NOT NULL`, `UNIQUE (DocumentId, PageNumber)`, partial index `IX_DocumentPages_Unreadable`),
  - External-content `DocumentPagesFts` (`USING fts5(Text, content='DocumentPages', content_rowid='Id', tokenize='unicode61 remove_diacritics 2')`) and sync triggers (`TR_DocumentPages_AI`, `TR_DocumentPages_AD`, `TR_DocumentPages_AU`);
  - Update `src/LexScholar.Infrastructure/WorkspaceDb.fs` (`DocumentIndexStateRow`, `DocumentPageRow`), `src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`, `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, and `src/LexScholar.Infrastructure/LibraryDeletionRepository.fs` (`metadataAbsent` asserting zero rows in `DocumentIndexStates` and `DocumentPages`);
  - Update existing migration-count and migration-list assertions in `tests/LexScholar.Infrastructure.Tests/DocumentSchemaTests.fs` (`6L -> 7L` + new migration ID), `tests/LexScholar.Infrastructure.Tests/WorkspaceDbTests.fs` (`currentMigrations`), and `tests/LexScholar.Server.Tests/WorkspaceStartupTests.fs` (`currentMigrations`);
  - Add schema, FTS5 diacritic/trigger, `ON DELETE CASCADE`, and FTS5 `integrity-check` tests in `tests/LexScholar.Infrastructure.Tests/DocumentRetrievalSchemaTests.fs` (registered in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`). ([evidence](evidence/t003-retrieval-schema.md))

- [x] T004 Implement SQLite FTS5 `src/LexScholar.Infrastructure/RetrievalRepository.fs` (registered in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`) and extend `src/LexScholar.Infrastructure/PdfText.fs`:
  - `RetrievalRepository`: `markPending`, `saveIndexedPages` (acquiring `LibraryCoordination.Mutation`, rechecking `LibraryDocuments` existence and `not (isPending)`, replacing `DocumentPages` and upserting `DocumentIndexStates` in one transaction), `markFailed` (sanitized `'document_unavailable' | 'extraction_failed'`), `listPendingOrMissing` (excluding unfinished `DeletionItems`), `search` (`bm25(DocumentPagesFts) ASC, DocumentId ASC, PageNumber ASC`, `snippet(DocumentPagesFts, 0, char(30), char(31), '…', 24)` parsed into `SnippetSegment list`, scope joins for `Library | Project | Document`, excluding pending deletions, returning `TotalHits` + `ScopeIndexCoverage`), `getDocumentIndex` (including `UnreadablePageNumbers`), `getScopeCoverage`, `getPageTexts` (F011 grounding loader excluding pending deletions), and `storeFor`.
  - `PdfText`: add `extractAllPages` (extracting all physical pages `1..document.NumberOfPages` of any already-imported library document via `VerifiedDocumentContent.openRead` without the 100-page summary cap, reusing `normalise`, so already-imported documents remain indexable even if `ImportLimits.MaxPages` is later lowered) and `extractSelectedPages` / `extractSelectedPagesWith` (extracting only validated `1..100` physical page numbers via `document.GetPage(pageNumber)` while preserving true physical `PageText.Number`, never renumbering).
  - Add repository and PDF extraction tests in `tests/LexScholar.Infrastructure.Tests/RetrievalRepositoryTests.fs` (registered in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`) and extend `tests/LexScholar.Infrastructure.Tests/PdfTextTests.fs`. ([evidence](evidence/t004-retrieval-infra.md))

**Checkpoint**: Domain rules, F011-ready `Retrieval.Store`, `RetrievalIndexer`, SQLite FTS5 migration + cascade triggers, `RetrievalRepository`, and `PdfText` full/subset extraction are verified in `Domain.Tests`, `Application.Tests`, and `Infrastructure.Tests`.

---

## Phase 3: User Story 1 - Search PDF passages locally by page across a project or the shared library (Priority: P1) 🎯 MVP

**Goal**: Deliver automatic local indexing on import, non-blocking startup backfill, deletion fencing, HTTP retrieval routes, and the Brazilian Portuguese search UI (in dedicated `RetrievalView.fs`) with highlighted excerpts, clickable `#page=N` new-tab jump links, and explicit image-only/no-OCR disclosures.

**Independent Test**: Import a multi-page Portuguese PDF and an image-only PDF into a project, wait deterministically for `RetrievalIndexer.WaitForIdle()`, search across project, single document, and shared library for diacritic variants, quoted phrases, prefixes, and punctuation-heavy legal citations, verify highlighted excerpts and `_blank`/`noopener` `#page=N` links, verify explicit Portuguese image-only/no-OCR disclosures on both non-empty and empty results, verify zero external network calls, and verify permanent library deletion removes the document from subsequent searches.

- [x] T005 [P] [US1] Implement `src/LexScholar.Server/RetrievalEndpoints.fs` (`GET /api/retrieval/search`, `GET /api/retrieval/status`, `GET /api/documents/{documentId:guid}/index`, and CSRF/Origin-protected `POST /api/retrieval/reindex` with 4 KiB body cap, returning exact ProblemDetails codes `invalid_query`, `invalid_scope`, `invalid_pagination`, `invalid_request`, `project_not_found`, `document_not_found` and zero query/PDF-text logging; plus optional `IndexExtraction` DI seam), register in `src/LexScholar.Server/LexScholar.Server.fsproj`, create/publish `RetrievalIndexer` (`app.Properties["LexScholar.RetrievalIndexer"]`, matching `SummaryJobs`), wire `app.Lifetime.ApplicationStarted` (kick off background backfill) and `app.Lifetime.ApplicationStopping` (drain `indexer.StopAsync()` before host/workspace disposal), and map `RetrievalEndpoints` in `src/LexScholar.Server/Endpoints.fs` (which runs strictly after `WorkspaceDb.initialize`, `LibraryDeletionRecovery.run`, and `StorageCleanup.run`, requiring zero edits to `Program.fs`), enqueue newly imported documents in `src/LexScholar.Server/LibraryEndpoints.fs`, and fence `RetrievalIndexer.FenceDocuments` alongside `SummaryJobs.FenceDocuments` on confirmed deletion admission in `src/LexScholar.Server/LibraryDeletionEndpoints.fs`; add `RetrievalIndexer` handshake helpers (`waitForIdle`, `waitForDocument`, optional `indexExtraction` DI seam) to `tests/LexScholar.Server.Tests/TestHarness.fs` and US1 HTTP contract, backfill, security, and deletion-fencing tests in `tests/LexScholar.Server.Tests/RetrievalContractTests.fs` (registered in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`). ([evidence](evidence/t005-retrieval-server.md))

- [x] T006 [P] [US1] Implement pure Elmish retrieval state in `src/LexScholar.Client/Retrieval.fs` (query draft, scope `Library | Project | Document`, request-number stale-response guards, deterministic pagination `offset`/`limit`, coverage loading & polling while `PendingDocuments > 0`, reindex action, per-document index status with `UnreadablePageNumbers`, and clearing stale results on project/document change), add Brazilian Portuguese search/coverage/no-OCR copy in `src/LexScholar.Client/Texts.fs` and retrieval error mappings in `src/LexScholar.Client/FailureTexts.fs`, create dedicated modular view `src/LexScholar.Client/RetrievalView.fs` (search bar, scope toggle, indexing progress & reindex control, image-only/no-OCR coverage disclosure banner, ranked results rendering `SnippetSegment` safely as plain text / `<mark>` with zero raw HTML, clickable `_blank`/`noopener` `/api/documents/{id}/content#page={N}` jump links, and pagination controls), register `Retrieval.fs` and `RetrievalView.fs` in `src/LexScholar.Client/LexScholar.Client.fsproj`, and add fast Elmish state tests in `tests/LexScholar.Browser.Tests/RetrievalStateTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`). ([evidence](evidence/t006-retrieval-client.md))

- [x] T007 [US1] Wire US1 search & jump-to-page UI thinly in `src/LexScholar.Client/App.fs` and `src/LexScholar.Client/wwwroot/app.css` (`RetrievalApi` HTTP client for `/api/retrieval/search`, `/api/retrieval/status`, `/api/documents/{id}/index`, `/api/retrieval/reindex`; top-bar/workspace **Buscar** mode delegating all markup to `RetrievalView.fs`; refreshing coverage after PDF import or library deletion), and add US1 Chromium and Firefox journeys in `tests/LexScholar.Browser.Tests/RetrievalJourneyTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`, using `Ui.fs`) verifying diacritic-insensitive & quoted-phrase search across project and shared library, highlighted snippets, clickable `#page=N` new-tab jump links, explicit Portuguese image-only/no-OCR disclosures, and permanent library deletion removing the document from search results. ([evidence](evidence/t007-retrieval-ui.md))

**Checkpoint**: User Story 1 (MVP) is complete and independently verifiable end-to-end across both browsers.

---

## Phase 4: User Story 2 - Summarize retrieved or selected pages of large (>100-page) PDFs (Priority: P2)

**Goal**: Lift the >100-page summarization blocker by letting the researcher search within a large PDF, select matching pages or enter bounded page ranges (`<= 100` pages), and generate or regenerate verified Brazilian Portuguese cited summaries with off-machine consent, partial-coverage transparency, and full F002 export/deletion compatibility.

**Independent Test**: Associate a 120-page PDF with a project, search inside it to select pages `105, 110, 118` (or enter a bounded range), verify off-machine consent discloses selected page count (and local Ollama skips consent), verify the generated Brazilian Portuguese summary cites only physical pages from `[105, 110, 118]` with working `#page=105` links and a clear partial-coverage notice (`3 de 120 páginas`), verify bare whole-document POST without `selectedPages` still returns `422 too_many_pages`, verify regeneration with feedback keeps the saved summary intact until completion, and verify F002 library export includes the partial summary cleanly.

- [x] T008 [P] [US2] Extend `src/LexScholar.Server/SummaryEndpoints.fs` to accept optional `selectedPages: int list option` on `POST /api/projects/{projectId:guid}/documents/{documentId:guid}/summary` and `POST .../summary/regenerate` within the existing 16 KiB body cap: preserve existing `SummaryEndpoints.PageExtraction` unchanged for whole-document tests (`selectedPages = None`), validate provided `selectedPages` via `PageSelection.validate` against `document.PageCount` (`400 invalid_page_selection` with `reason: "empty_selection" | "too_many_selected_pages" | "page_out_of_range" | "invalid_selection_format"`), keep `selectedPages = None` on `> 100`-page PDFs returning `422 too_many_pages`, extract only the validated physical subset via `PdfText.extractSelectedPages` (preserving true physical `PageText.Number`), include optional `selectedPageCount` (`readable.Readable.Length`, the exact readable selected pages about to leave the machine) in `409 confirmation_required` ProblemDetails when `selectedPages` is provided, and keep `DocumentSummaries` v1 and `LibraryExport` v1 unchanged; add an in-memory synthetic >100-page PDF test helper and US2 contract tests in `tests/LexScholar.Server.Tests/LargePdfSummaryContractTests.fs` (registered in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`) covering validation errors, cloud consent & local zero-consent subset summarization, verified physical citations, unreadable subset handling (`422 no_text` / `not_enough_text` / partial `unreadablePages`), regeneration with same/new `selectedPages`, and F002 ZIP export of a saved partial summary. ([evidence](evidence/t008-large-pdf-summary-server.md))

- [x] T009 [P] [US2] Extend client Elmish summary/retrieval state and `RetrievalView.fs` for US2 in `src/LexScholar.Client/Summary.fs`, `src/LexScholar.Client/SummaryStatus.fs`, `src/LexScholar.Client/Retrieval.fs`, `src/LexScholar.Client/RetrievalView.fs`, `src/LexScholar.Client/Texts.fs`, and `src/LexScholar.Client/FailureTexts.fs`: carry optional `SelectedPages: int list` on `Summary.Send`, `SendWithInstruction`, and `RegenerateSummary` effects (`requestBodyWithInstructionAndPages`), add `InvalidPageSelection` failure & optional `SelectedPageCount` on `Summary.ConfirmTarget`, add in-document search + hit checkboxes + `"Selecionar páginas encontradas (até 100)"` + local range-expression input (`"1-25, 42, 105-120"`) + selected counter (`X / 100 páginas`) + unreadable-page selection warning + partial-coverage banner (`Resumo parcial: X de Y páginas`) in `RetrievalView.fs`, and default >100-page regeneration to the current selection or saved `PagesCovered`; add fast Elmish state tests in `tests/LexScholar.Browser.Tests/SummaryStateTests.fs` and `tests/LexScholar.Browser.Tests/RetrievalStateTests.fs`. ([evidence](evidence/t009-large-pdf-summary-client.md))

- [x] T010 [US2] Wire US2 in-document search-to-summarize & regeneration controls thinly in `src/LexScholar.Client/App.fs` and `src/LexScholar.Client/wwwroot/app.css` (sending `selectedPages` in `Api.summarize` / `Api.regenerate`, showing selected page count in `.send-dialog` off-machine confirmation, rendering `RetrievalView.largeDocumentSelector` on >100-page PDFs and partial-coverage banner in `summaryView`), and add US2 Chromium and Firefox journeys in `tests/LexScholar.Browser.Tests/LargePdfSummaryJourneyTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`, using `Ui.fs`) exercising >100-page in-document search, page selection & range input, cloud consent with selected page count, Brazilian Portuguese summary with physical `#page=105+` citation links, partial-coverage disclosure, regeneration with feedback, and F002 library export. ([evidence](evidence/t010-large-pdf-summary-ui.md))

**Checkpoint**: Both User Story 1 and User Story 2 are complete, independently verified, and CI-green.

---

## Phase 5: Hardening, F011 Port Verification & Polish

**Purpose**: Verify cross-cutting startup backfill, deletion/export/log hygiene, and F011 retrieval-port readiness, then reconcile user-facing and agent documentation.

- [x] T011 Add cross-cutting hygiene, race, and F011-port verification tests in `tests/LexScholar.Server.Tests/RetrievalHygieneTests.fs` (registered in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`): (1) startup backfill on a workspace with pre-existing unindexed PDFs completes cleanly without blocking startup and skips pending-deletion documents, (2) deleting a PDF mid-indexing (using a deterministic extraction handshake) fences the indexer, cascades `DocumentIndexStates`/`DocumentPages`, clears `DocumentPagesFts` (`integrity-check` passes), and yields zero search hits, (3) `POST /api/library/export` ZIP includes original PDFs and saved partial summaries with zero duplicated index dumps, (4) `CapturingProvider` host logs contain zero search queries, PDF text, or search snippets across indexing, search, and error paths, and (5) `Retrieval.search` + `Retrieval.loadPassages` loads ranked grounded page texts across multiple project PDFs with `ScopeIndexCoverage` directly through `Retrieval.Store` (verifying F011 reuse readiness). ([evidence](evidence/t011-retrieval-hygiene.md))

- [x] T012 Reconcile `docs/local-workspace.md` (document local SQLite FTS5 indexing, rebuildable index exclusion from ZIP exports, image-only/no-OCR disclosure, lexical prefix search vs. stemming limit, and >100-page subset summarization), `docs/specification-index.md`, `docs/agents/codebase.md` (document `Domain/Retrieval.fs`, `Application/Retrieval.fs` F011 port, `Application/RetrievalIndexer.fs`, `Migrations/DocumentRetrievalIndex.fs`, `RetrievalRepository.fs`, `RetrievalEndpoints.fs`, `Client/Retrieval.fs`, and `Client/RetrievalView.fs`), and `AGENTS.md` (active release branch pointer `release/0.7.0`); record final validation evidence against `specs/008-large-pdfs-local-retrieval/quickstart.md` in `specs/008-large-pdfs-local-retrieval/evidence/t012-docs-quickstart.md`. ([evidence](evidence/t012-docs-quickstart.md))

---

## Dependencies & Execution Order

### Phase Dependencies

- **Foundational (`T001` → `T002` → `T003` → `T004`)**:
  - `T001` (Domain `Retrieval.fs` + `PageSelection`)
  - `T002` (Application `Retrieval.fs` F011 port + `RetrievalIndexer.fs`) depends on `T001`
  - `T003` (SQLite FTS5 migration + triggers + `LibraryDeletionRepository.metadataAbsent` + migration-count test updates) depends on `T001` (sequential with `T002` to keep the foundational chain clean)
  - `T004` (`RetrievalRepository.fs` + `PdfText.fs` full/subset extraction) depends on `T002` and `T003` (both `T003` and `T004` register files in `LexScholar.Infrastructure.fsproj`, so strictly sequential)
- **User Story 1 (`T005`, `T006` → `T007`)**:
  - `T005 [P] [US1]` (Server `RetrievalEndpoints` + startup backfill + import/deletion wiring) and `T006 [P] [US1]` (Client `Retrieval.fs` + `RetrievalView.fs` + `Texts`/`FailureTexts` + Elmish state tests) touch strictly disjoint files (including disjoint `.fsproj` files) and can run in parallel after `T004`.
  - `T007 [US1]` (Thin `App.fs`/`app.css` US1 wiring + Chromium/Firefox `RetrievalJourneyTests.fs`) depends on `T005` and `T006`.
- **User Story 2 (`T008`, `T009` → `T010`)**:
  - `T008 [P] [US2]` (Server `SummaryEndpoints.fs` optional `selectedPages` + `LargePdfSummaryContractTests.fs`) and `T009 [P] [US2]` (Client `Summary.fs`/`SummaryStatus.fs`/`Retrieval.fs`/`RetrievalView.fs`/`Texts.fs`/`FailureTexts.fs` + state tests) touch strictly disjoint files (including disjoint `.fsproj` files) and can run in parallel after `T007`.
  - `T010 [US2]` (Thin `App.fs`/`app.css` US2 wiring + Chromium/Firefox `LargePdfSummaryJourneyTests.fs`) depends on `T008` and `T009`.
- **Hardening & Polish (`T011` → `T012`)**:
  - `T011` (End-to-end startup backfill, deletion-during-indexing race, export/log hygiene & F011 port verification) depends on `T008` (and runs cleanly after `T010`).
  - `T012` (Docs reconciliation + quickstart evidence) depends on `T011`; docs-only PR exercising the fast CI path.

### Dependency DAG

```text
T001 (Domain Retrieval.fs & PageSelection)
 └── T002 (Application Retrieval.fs F011 port & RetrievalIndexer.fs)
      └── T003 (SQLite FTS5 migration, triggers, deletion absent check & migration-count tests)
           └── T004 (RetrievalRepository.fs & PdfText full/subset extraction)
                 ├── T005 [P] [US1] (Server RetrievalEndpoints, backfill & import/deletion wiring)
                 └── T006 [P] [US1] (Client Retrieval.fs, RetrievalView.fs & Elmish state tests)
                       └── T007 [US1] (App.fs/app.css US1 wiring & Chromium/Firefox search journeys)
                             ├── T008 [P] [US2] (Server SummaryEndpoints selectedPages & contract tests)
                             └── T009 [P] [US2] (Client Summary/RetrievalView selectedPages & state tests)
                                   └── T010 [US2] (App.fs/app.css US2 wiring & >100-page browser journeys)
                                         └── T011 (Backfill, deletion-race, export/log hygiene & F011 port tests)
                                               └── T012 (Docs reconciliation & quickstart evidence)
```

## Implementation Strategy

- **MVP First (`T001`–`T007`)**: Delivers full User Story 1 (local SQLite FTS5 per-page indexing, startup backfill, deletion fencing, diacritic-insensitive/phrase/prefix search across project/document/library, highlighted excerpts, `#page=N` jump links, and image-only/no-OCR disclosures).
- **Incremental US2 (`T008`–`T010`)**: Layers bounded `<= 100`-page search-to-summarize and non-destructive regeneration for >100-page PDFs with verified physical citations, off-machine consent, partial-coverage disclosure, and F002 export/deletion compatibility.
- **Per-PR CI discipline**: Every task branches from and targets `release/0.7.0`, builds with `-warnaserror`, passes `scripts/check.sh <Txxx>`, dual-lane CI (`linux-x64` + `macos-arm64`), and `scripts/gpt-review.sh <pr> --post` before squash-merging.
