# Research & Design Decisions: Large PDFs & Local Retrieval (F008)

**Feature**: [spec.md](spec.md) · **Discovery Input**: [s002-synthetic/README.md](../../docs/discovery/s002-synthetic/README.md) (`$16h`)

## R1. Local Full-Text Engine: SQLite FTS5 (`unicode61 remove_diacritics 2`) with Zero New Packages

- **Decision**: Use SQLite's built-in **FTS5** virtual table (`DocumentPagesFts`) with tokenizer `unicode61 remove_diacritics 2` and external content backed by `DocumentPages` (`content='DocumentPages'`, `content_rowid='Id'`), synchronized via `AFTER INSERT` / `AFTER DELETE` / `AFTER UPDATE` triggers.
- **Verification of existing SQLite package**: Directly inspected the repo's already-pinned `Microsoft.EntityFrameworkCore.Sqlite 10.0.14` transitive native binaries in `SQLitePCLRaw.lib.e_sqlite3 2.1.13` for both supported target platforms:
  - `runtimes/linux-x64/native/libe_sqlite3.so` — contains `ENABLE_FTS5`, `unicode61`, `remove_diacritics=2`.
  - `runtimes/osx-arm64/native/libe_sqlite3.dylib` — contains `ENABLE_FTS5`, `unicode61`, `remove_diacritics=2`.
  - Automated infrastructure tests in T003 (`DocumentRetrievalSchemaTests.fs`) will additionally execute real FTS5 DDL, `MATCH`, `bm25(...)`, `snippet(...)`, `ON DELETE CASCADE` trigger cleanup, and `INSERT INTO DocumentPagesFts(DocumentPagesFts) VALUES('integrity-check')` on both `linux-x64` and `macos-arm64` CI lanes.
- **Rationale**:
  - **Zero new NuGet packages**: satisfies the owner constraint and Constitution Principle V (simplicity).
  - **Single local database**: lives inside `workspace.sqlite` under the existing `DataDirectoryLock` and WAL/transaction model; no separate search daemon, sidecar index directory, or cross-store crash-recovery problem.
  - **External content avoids text duplication**: `DocumentPages` stores normalized per-page text once (serving both snippet generation and F011's `GetPageTexts` grounding seam), while `DocumentPagesFts` stores only the inverted token index.
  - **Diacritic insensitivity for Portuguese**: `remove_diacritics 2` strips diacritics from all Latin characters (including `ç`, `ã`, `õ`, `é`, `á`, `í`, `ó`, `ú`, `â`, `ê`, `ô`), matching `constituicao` ↔ `Constituição` and `indenizacao` ↔ `indenização` (verified in S002).
  - **Atomic deletion via `ON DELETE CASCADE` + triggers**: verified empirically on SQLite that deleting a parent `LibraryDocuments` row cascades to `DocumentPages`, fires `TR_DocumentPages_AD`, removes all corresponding postings from `DocumentPagesFts`, and passes FTS5 `integrity-check`.
- **Alternatives considered**:
  - **Bundled Portuguese Snowball stemmer / Lucene.NET**: rejected for F008. SQLite does not ship a Portuguese FTS5 stemmer (only English `porter`); adding Lucene.NET or a native custom FTS5 tokenizer introduces new packages, native cross-platform build complexity (Linux x64 + macOS ARM64), or a separate on-disk index to coordinate with F002 deletion. Instead, F008 provides **safe trailing prefix matching (`trabalhador*` → `"trabalhador"*`)** as an immediate lexical bridge for Portuguese inflections (`trabalhador*` matches `trabalhador`/`trabalhadores`, `indeniz*` matches `indenizar`/`indenização`), while documenting stemming limits honestly.
  - **Vector database / local embeddings**: rejected under Constitution Principle V and zero-new-package constraint; legal research heavily depends on exact statutory terms, case citations, and phrases where lexical BM25 retrieval excels with deterministic, reproducible results.
  - **Contentless FTS5 (`content=''`)**: rejected because contentless FTS5 cannot run `snippet(...)` or return full page texts for F011 without still joining a separate text table anyway; external-content FTS5 (`content='DocumentPages'`) gives full `snippet(...)` support plus F011 page-text loading with single-copy text storage.

## R2. Safe FTS5 Query Parsing & XSS-Free Snippet Highlighting

- **Decision**:
  - Parse user search input in pure domain code (`LexScholar.Domain/Retrieval.fs`, `RetrievalQuery.parse`) before building an FTS5 `MATCH` expression:
    - Reject blank queries or queries `> 500` characters (`InvalidQuery`).
    - Extract quoted phrases (`"..."`) and plain tokens (sequences of Unicode letters/digits, keeping internal apostrophes/numbers cleanly split into lexical tokens), capping total clauses at `20` to bound query cost.
    - Wrap every extracted term/phrase in double quotes (`"term"`, `"danos morais"`), and allow an explicit trailing `*` on tokens with `>= 2` alphanumeric characters (`"trabalhador"*`).
    - Join clauses with space (FTS5 implicit `AND`).
  - Use non-printable ASCII sentinels `\u001E` (start) and `\u001F` (end) in SQLite's `snippet(DocumentPagesFts, 0, char(30), char(31), '…', 24)` and parse them in `RetrievalRepository` into structured `SnippetSegment list` (`{ Text: string; IsMatch: bool }`).
- **Rationale**:
  - Quoting every term prevents FTS5 syntax errors on legal punctuation (`art. 5º`, `lei 14.133/2021`, `OAB/SP`, unmatched `"`, `:`, `-`, `(`, `)`) and treats words like `not`, `or`, `near` as ordinary literal words instead of FTS5 operators.
  - Because `PdfText.normalise` strips all `Char.IsControl` characters before indexing, `\u001E` and `\u001F` can never collide with PDF text. Converting sentinels into `SnippetSegment` records lets Bolero render plain `text` nodes inside `<mark>` tags with **zero raw HTML injection / XSS risk** (matching F007's rendering discipline).
- **Alternatives considered**:
  - Passing raw user input to SQLite `MATCH` and catching `SqliteException`: rejected because ordinary Portuguese legal citations (`art. 5º`, `14.133/2021`, `c/c`) fail with FTS5 syntax errors.
  - Emitting `<mark>...</mark>` HTML from SQLite `snippet(...)`: rejected because rendering raw HTML in Bolero requires `MarkupString` and creates XSS exposure if PDF text contains `<script>` or angle brackets.

## R3. Indexing Lifecycle: Background Single-Worker Queue, Startup Backfill, and F002 Deletion Fencing

- **Decision**:
  - Run PDF text extraction and indexing in a **host-owned, single-worker background `RetrievalIndexer`** (`src/LexScholar.Application/RetrievalIndexer.fs`), created in `Endpoints.fs` (which runs strictly after `WorkspaceDb.initialize`, `LibraryDeletionRecovery.run`, and `StorageCleanup.run`). Wire `app.Lifetime.ApplicationStarted` to kick off background backfill once the host starts serving and `app.Lifetime.ApplicationStopping` to invoke `indexer.StopAsync().GetAwaiter().GetResult()` so host shutdown cancels and **awaits** clean worker exit before `app.StopAsync()` returns (preventing shutdown or `TemporaryWorkspace.Dispose()` SQLite races in tests and production with zero changes to `Program.fs`).
  - **On new PDF import (`POST /api/documents`)**: after `ImportDocument` commits a new `LibraryDocument`, mark its `DocumentIndexStates` row `'pending'` and enqueue its `DocumentId` to `RetrievalIndexer` without blocking the HTTP upload response or holding `LibraryCoordination.FileLease`.
  - **On startup**: scan `LibraryDocuments` for documents with no `DocumentIndexStates` row, `Status = 'pending'`, or `IndexVersion < currentVersion`, excluding any document with an unfinished `DeletionItems` row (`Status <> 'deleted'`), and enqueue them in the background. Workspace HTTP serving starts immediately without waiting for backfill.
  - **On permanent library deletion (`LibraryDeletion.admitFenced`)**: call `RetrievalIndexer.FenceDocuments(documentIds)` under the same admission boundary as `SummaryJobs.FenceDocuments(documentIds)` to immediately cancel active/queued indexing for those documents. Before committing extracted pages to SQLite, `RetrievalIndexer` acquires `LibraryCoordination.Mutation`, rechecks that the document still exists in `LibraryDocuments` and is not pending deletion, and commits `DocumentPages` + `DocumentIndexStates` in one SQLite transaction.
  - **Persistent status simplicity**: store only `'pending' | 'indexed' | 'failed'` on disk (no persisted `'indexing'` state), so an abrupt process crash never leaves stuck rows—any unindexed document is automatically resumed on next startup.
  - **Deterministic test handshakes**: expose `WaitForIdle()` and `WaitForDocument(documentId)` tasks plus an optional test extraction seam (matching `SummaryJobs.Settled` and `SummaryEndpoints.PageExtraction`) so tests never sleep or poll.
- **Rationale**:
  - Extracting up to 2,000 pages of a complex real-world PDF can take several seconds; running it asynchronously with concurrency = 1 keeps imports responsive, bounds peak memory (only one PDF open in PdfPig at a time), avoids holding `LibraryCoordination.FileLease` across multi-second parsing (preventing import/export stalls), and preserves every existing F001/F002 import and deletion race contract.
  - Checking `isPending` inside `coordination.Mutation` right before commit guarantees a cancelled/fenced extraction can never write orphaned index rows after deletion metadata removal.
- **Alternatives considered**:
  - Synchronous indexing inside `POST /api/documents`: rejected because large 1,000–2,000-page PDFs could stall uploads and hold `FileLease` during multi-second PdfPig extraction.
  - Synchronous startup backfill before Kestrel starts listening: rejected because upgrading a workspace with dozens of large PDFs would delay startup and trip startup timeouts (`ProcessHarness` 30s handshake).
  - Holding `FileLease` across PdfPig extraction: rejected because `FileLease` is an exclusive `SemaphoreSlim(1, 1)` used by imports, exports, and deletions; on Linux/macOS POSIX, opening via `VerifiedDocumentContent.openRead` is safe while deletion fencing cancels the token and `coordination.Mutation` guards the DB commit.

## R4. Library Export (`LibraryExport`) Zero-Duplication Policy

- **Decision**: **Exclude** `DocumentIndexStates`, `DocumentPages`, and `DocumentPagesFts` from F002 `LibraryExport` ZIP archives (`lexscholar-library` format `version: 1`), while continuing to export all original PDFs (`pdf/<id>.pdf`) and all saved summaries (including partial-page summaries of >100-page PDFs, whose `pagesCovered` and `unreadablePages` fields are already part of `manifest.json` and `summaries/<project>/<document>.txt`).
- **Rationale**:
  - Every original PDF is already exported verbatim inside `pdf/<id>.pdf`.
  - Per-page extracted text and FTS5 postings are 100% locally derived, rebuildable artifacts from those PDFs; duplicating megabytes of extracted text into the ZIP would bloat export archives, slow down streamed export I/O, and break/churn `manifest.json` v1 without adding portable researcher value (the export explicitly states it is not a LexScholar restore format).
  - Under Constitution Principle II: original research materials and AI-generated summaries remain fully exportable, permanent deletion removes 100% of indexed pages and index metadata alongside the document, and user-facing docs (`docs/local-workspace.md`) transparently document that the local search index is rebuildable and excluded from ZIP exports.
- **Alternatives considered**:
  - Including per-page JSON/text files in the export ZIP: rejected due to storage/size duplication and unnecessary export schema version bump.

## R5. Bounded Page-Subset Summarization for >100-Page PDFs

- **Decision**:
  - Extend `POST /api/projects/{projectId:guid}/documents/{documentId:guid}/summary` and `POST .../summary/regenerate` with an optional JSON field `"selectedPages": [105, 110, 118]`.
  - **Backward compatibility**:
    - Omitting `selectedPages` (or passing `null`) preserves exact existing behavior: summarizes all pages `1..N` when `N <= 100`, or returns `422 too_many_pages` when `N > 100`.
    - Supplying `selectedPages` accepts `1..100` unique valid 1-based physical page numbers (`1 <= p <= document.PageCount`) for ANY document (including >100-page PDFs up to `ImportLimits.MaxPages`).
  - **Extraction**: add `PdfText.extractSelectedPages` / `extractSelectedPagesWith` using `VerifiedDocumentContent.openRead` + `document.GetPage(pageNumber)` for only the requested physical pages, preserving each page's true physical `PageText.Number` (never renumbered to `1..K`).
  - **Zero schema churn on `DocumentSummaries`**: `StoredSummary` already persists `PagesCovered: int list` and `UnreadablePages: int list` (`version: 1`). Combined with `LibraryDocument.PageCount`, the client and `LibraryExport` already know the exact physical pages covered and whether coverage is partial (`PagesCovered.Length + UnreadablePages.Length < PageCount`).
  - **Regeneration default on >100-page PDFs**: when regenerating a saved summary on a >100-page PDF, the client sends the researcher's currently selected pages (defaulting to the saved summary's `PagesCovered` if the user did not modify the selection) so feedback-driven regeneration works smoothly without hitting `too_many_pages`.
- **Rationale**:
  - Extracting directly from the verified original PDF guarantees the exact `VerifiedDocumentContent` file-availability check (`503 document_unavailable` if the PDF was altered/deleted on disk), works immediately even if background FTS5 indexing has not finished yet, and reuses `Summaries.readability`, `Summaries.chunk`, `Summarize.summarizeWithInstruction`, and `Summaries.parsePoints` completely unchanged—automatically enforcing that every citation belongs to the actual sent physical page subset!
  - Keeping the 100-page per-send cap bounds token cost, request latency, and map-combine rounds consistently with existing F003/F006 guarantees.
- **Alternatives considered**:
  - Reading selected page text from `DocumentPages` instead of the PDF file: rejected for summarization because it would bypass `VerifiedDocumentContent`'s byte-length integrity check or fail if indexing was still pending.
  - Lifting the whole-document 100-page cap unconditionally (sending all 2,000 pages to an LLM): rejected due to extreme token cost, provider context/rate limits, multi-minute map-combine timeouts, and degraded summary quality; researcher-guided retrieval + bounded subset selection gives better precision and cost control.
  - Adding a new `SelectedPages` column to `DocumentSummaries` or bumping JSON `version: 2`: rejected as unnecessary duplication since `PagesCovered` + `UnreadablePages` already record the exact physical pages processed from the selection and `LibraryDocument.PageCount` is already stored.

## R6. F011-Ready Application Retrieval Port & Thin Client View Split

- **Decision**:
  - Define a clean, functional-first capability record `Retrieval.Store` in `src/LexScholar.Application/Retrieval.fs` with `Search`, `GetDocumentIndex`, `GetScopeCoverage`, and `GetPageTexts: (Guid * int) list -> IndexedPageContent list` plus pure workflow functions (`Retrieval.search`, `Retrieval.documentIndex`, `Retrieval.scopeCoverage`, `Retrieval.loadPassages`).
  - Keep `src/LexScholar.Client/App.fs` (already 2,252 lines) thin by placing all new F008 search, coverage/image-only disclosure, jump-to-page result list, and in-document page-selection UI rendering into a dedicated `src/LexScholar.Client/RetrievalView.fs` module paired with pure Elmish state in `src/LexScholar.Client/Retrieval.fs`.
- **Rationale**:
  - F011 (project-wide grounded Q&A) will need to query ranked passages across a project (`Retrieval.search` with `RetrievalScope.Project projectId`), inspect unreadable-page coverage (`ScopeIndexCoverage`), and fetch the full normalized page texts of the top-K hits (`Retrieval.loadPassages`) to build grounded prompts with verifiable `(DocumentId, PageNumber)` citations. Having `Retrieval.Store` + `GetPageTexts` tested and shipped in F008 lets F011 compose directly over F008 without refactoring.
  - Splitting `RetrievalView.fs` out of `App.fs` keeps Bolero view code maintainable and testable without introducing a new client project.
- **Alternatives considered**:
  - Putting FTS5 SQL directly inside `RetrievalEndpoints.fs`: rejected because it violates LexScholar's layered architecture (`Domain <- Application <- Infrastructure <- Server`) and would block F011 reuse.
  - Adding new views directly inside `App.fs`: rejected because `App.fs` is already 2,252 lines and F008 adds both workspace search and in-document page-selection UI.
