# Evidence: T012 — Documentation Reconciliation & Quickstart Validation (F008)

## Scope

Documentation-only reconciliation (markdown only; no `.fs`, `.fsproj`, `.css`, `.json`, or workflow files changed, so this PR takes the docs fast CI path):

- `docs/local-workspace.md`: local SQLite FTS5 per-page indexing (`unicode61 remove_diacritics 2`, automatic indexing on import, non-blocking startup backfill, manual reindex from the search view); the derived, locally rebuildable index is intentionally excluded from F002 ZIP library exports (original PDFs, `manifest.json`, saved summaries only); explicit Brazilian Portuguese image-only/no-OCR disclosures (scanned pages cannot be searched or summarized without a text layer — no OCR); lexical prefix search (`termo*`) and exact phrase search (`"..."`) versus the no-Portuguese-stemmer limitation; and `>100`-page subset summarization (in-document search, hit selection, bounded range expressions `<= 100` physical pages, off-machine consent disclosing the selected readable page count, physical `#page=N` citations, partial-coverage disclosure, non-destructive regeneration).
- `docs/specification-index.md`: F008 (`specs/008-large-pdfs-local-retrieval/`) marked Complete on `release/0.7.0` (`T001`–`T012`).
- `docs/agents/codebase.md`: F008 code map and patterns — `src/LexScholar.Domain/Retrieval.fs`, `src/LexScholar.Application/Retrieval.fs` (F011-ready port: `Store`, `search`, `loadPassages`) and `RetrievalIndexer.fs`, `src/LexScholar.Infrastructure/Migrations/DocumentRetrievalIndex.fs`, `RetrievalRepository.fs` & `PdfText.fs` (`extractAllPages`, `extractSelectedPages`), `src/LexScholar.Server/RetrievalEndpoints.fs` (`/api/retrieval/search`, `/api/retrieval/status`, `/api/documents/{id}/index`, `/api/retrieval/reindex`) and `SummaryEndpoints.fs` (`selectedPages` + `selectedPageCount`), `src/LexScholar.Client/Retrieval.fs` & `RetrievalView.fs` (US1 search view, US2 `largeDocumentSelector`/`partialCoverageBanner`, zero-raw-HTML `SnippetSegment` rendering).
- `docs/product/vision-roadmap.md`: F008 status updated to Complete on `release/0.7.0`.
- `AGENTS.md`: active release branch pointer `release/0.6.0` → `release/0.7.0` (no other section touched).

## Quickstart Scenario Mapping

Every step in [`quickstart.md`](../quickstart.md) maps to automated tests verified in the `T001`–`T011` evidence files (all merged into `release/0.7.0`). No step relies on manual-only verification.

### Scenario 1 — Local diacritic-insensitive search, jump-to-page & image-only flagging (SC-001, SC-002)

| Quickstart step | Verified by |
|---|---|
| Import a multi-page Portuguese PDF (`Constituição`, `indenização`, `"danos morais"`) and an image-only PDF; automatic local indexing on import | T004 ([evidence](t004-retrieval-infra.md): `PdfText.extractAllPages`, repository save/search on real fixtures); T005 ([evidence](t005-retrieval-server.md): import enqueue, `/api/retrieval/status` convergence) |
| Search `constituicao`, `"danos morais"`, `indeniz*`, and punctuation-heavy queries (`art. 5º lei 14.133/2021`) in project scope | T001 ([evidence](t001-retrieval-domain.md): safe clause quoting, phrases/prefixes, reserved words); T003 ([evidence](t003-retrieval-schema.md): `unicode61 remove_diacritics 2`, phrases, prefixes at the SQLite layer); T004 (BM25 ranking, scope joins, deterministic tie-breaks); T005 (HTTP contract, exact ProblemDetails codes) |
| Ranked matches with highlighted excerpts and exact 1-based physical page numbers | T004 (`snippet(...)` → `SnippetSegment list`); T006 ([evidence](t006-retrieval-client.md): `RetrievalView.fs` renders segments as plain text/`<mark>`, zero raw HTML) |
| Page link opens `/api/documents/{id}/content#page={N}` in a new tab (`_blank`/`noopener`) | T007 ([evidence](t007-retrieval-ui.md): Chromium + Firefox `RetrievalJourneyTests` verify highlighted snippets and `#page=1` new-tab links matching the physical page badge) |
| Coverage disclosure reports the image-only PDF's unreadable page count in Brazilian Portuguese with a no-OCR notice, including on zero hits | T005 (coverage endpoints); T006 (coverage/no-OCR copy, polling while pending); T007 (explicit Portuguese image-only/no-OCR disclosure journey, both browsers) |
| Project B hides Project A's document; **Biblioteca** scope finds it across the shared library | T004 (scope isolation `Library | Project | Document`); T005/T007 (project vs. library scope journeys) |
| Zero external network requests during indexing or searching | T005/T007 contract and journey checks; T011 ([evidence](t011-retrieval-hygiene.md): `CapturingProvider` host logs contain zero queries/PDF text/snippets across indexing, search, and error paths) |

### Scenario 2 — Large (>100-page) PDF search-to-summarize & regeneration (SC-003)

| Quickstart step | Verified by |
|---|---|
| Import a 120-page PDF with distinctive content on pages 105/110/118; summary panel explains in Portuguese that >100 pages require selecting up to 100 pages | T008 ([evidence](t008-large-pdf-summary-server.md): synthetic >100-page fixture, `422 too_many_pages` preserved without `selectedPages`); T009 ([evidence](t009-large-pdf-summary-client.md): large-document state, selector copy) |
| In-document search or range entry (`105, 110, 118`, `100-120`), select pages, **Resumir páginas selecionadas** | T009 (hit selection capped at 100, range-expression parsing/errors, `X / 100 páginas` counter, unreadable-page warning); T010/PR #271 (`LargePdfSummaryJourneyTests`, Chromium + Firefox: in-document hits, `retrieval-select-hit-pages` + range `"105, 110, 118"`, counter `3 / 100 páginas`) |
| Cloud provider: native confirmation discloses provider/host/model/selected page count; cancelling sends nothing. Local Ollama: no confirmation | T008 (cloud consent carries `selectedPageCount`; local loopback zero-consent subset summarization); T009 (`confirmation_required` `selectedPageCount` parsing); T010/PR #271 (`.send-dialog` discloses `selectedPageCountNotice 3` end-to-end in both browsers) |
| Summary cites only physical pages from the sent subset (`105`, `110`, `118`), links `#page=105…`, partial-coverage banner shows covered pages out of 120 | T008 (verified physical citations, hallucinated out-of-subset citations omitted and counted); T010/PR #271 (`#page=105`/`#page=110`/`#page=118` citation links, `partial-coverage-banner` “Resumo parcial: 3 de 120 páginas”) |
| `>100` pages, `0` pages, out-of-range, or unreadable-only selections rejected locally in Portuguese; zero provider requests | T001 (`PageSelection.validate` + `parseRangeExpression`); T008 (`400 invalid_page_selection` reasons, `422 no_text`/`not_enough_text`, partial `unreadablePages`); T009 (Elmish state tests) |
| Regeneration with feedback keeps the saved summary intact, defaults to selected/covered pages, fresh cloud consent, non-destructive cancellation | T008 (regeneration with same/new `selectedPages`); T009 (`>100`-page regeneration defaults to `PagesCovered`); T010/PR #271 (regeneration journey: consent discloses 2 narrowed pages, new text replaces old points, citations `#page=105`/`#page=118` only) |

### Scenario 3 — Startup backfill, F002 deletion cleanup, export & privacy hygiene (SC-004, SC-005)

| Quickstart step | Verified by |
|---|---|
| Restart on a pre-`0.6.0` workspace: HTTP serving starts immediately while background backfill converges `pendingDocuments = 0`; pending-deletion documents skipped | T005 (backfill on `ApplicationStarted`); T011 (startup backfill completes while extraction is still held open; pending-deletion document gets 404 and zero index rows) |
| Permanent library deletion fences indexing, cascades `DocumentIndexStates`/`DocumentPages`, clears `DocumentPagesFts` (`integrity-check`), zero subsequent hits | T003 (`ON DELETE CASCADE`, trigger sync, `integrity-check`); T007/T011 (deletion during held indexing cancels extraction, FTS token count drops to 0, zero search hits) |
| Export ZIP contains original PDFs and saved partial summaries (`manifest.json`, `summaries/<project>/<document>.txt`) with zero index dumps | T008 (F002 ZIP export of a saved partial summary); T011 (positive ZIP entry assertions, zero index/fts/page entries, zero PDF-text canaries in non-PDF entries); T010/PR #271 journey re-verifies export after regeneration |
| Zero PDF text/search excerpts in host logs; identical behavior in Chromium and Firefox on Linux/macOS | T011 (`CapturingProvider` sensitivity-checked: removing the indexer warning makes the hygiene test fail, proving capture is real); dual-lane CI (below) runs both Playwright browsers natively on `linux-x64` and `macos-arm64` |

## Dual-Lane CI Verification (`release/0.7.0`)

Each merged code slice recorded dual-lane native `linux-x64` (Ubuntu 24.04) and `macos-arm64` (macOS 15) CI — restore, `-warnaserror` Release build, candidate packaging, full suite including both Playwright browsers, zero skips — in its own evidence file, on its PR against `release/0.7.0`:

| Slice | Evidence | PR |
|---|---|---|
| T001 — Domain `Retrieval.fs` | [t001-retrieval-domain.md](t001-retrieval-domain.md) | #258 |
| T002 — Application port + indexer | [t002-retrieval-app.md](t002-retrieval-app.md) | #259 |
| T003 — FTS5 migration/triggers | [t003-retrieval-schema.md](t003-retrieval-schema.md) | #261 |
| T004 — Repository + `PdfText` extraction | [t004-retrieval-infra.md](t004-retrieval-infra.md) | #262 |
| T005 — Server endpoints/backfill/fencing | [t005-retrieval-server.md](t005-retrieval-server.md) | #265 |
| T006 — Client Elmish state + `RetrievalView.fs` | [t006-retrieval-client.md](t006-retrieval-client.md) | #260 |
| T007 — US1 UI wiring + journeys | [t007-retrieval-ui.md](t007-retrieval-ui.md) | #270 |
| T008 — Server `selectedPages` | [t008-large-pdf-summary-server.md](t008-large-pdf-summary-server.md) | #266 |
| T009 — Client `selectedPages` state/selector | [t009-large-pdf-summary-client.md](t009-large-pdf-summary-client.md) | #268 |
| T010 — US2 UI wiring + journeys | [t010-large-pdf-summary-ui.md](t010-large-pdf-summary-ui.md) | #271 |
| T011 — Hygiene, deletion race, F011 port | [t011-retrieval-hygiene.md](t011-retrieval-hygiene.md) | #269 |

Per-slice evidence records the dual-lane CI verification without per-run IDs, so no run IDs are invented here. This T012 PR itself is docs-only and runs the fast-path `build-and-test` plus `gpt-review`.

## Limitations

- All verification is automated (`TemporaryWorkspace`, synthetic PDFs, `FakeChatService`); no real research PDFs, live summary providers, or owner manual acceptance are claimed.
- Browser evidence covers Playwright Chromium/Firefox PDF-viewer behavior only; native viewer rendering remains the browser's own behavior.
- T012 changes documentation only — no code was re-run for this task beyond the docs fast-path CI on this PR.
