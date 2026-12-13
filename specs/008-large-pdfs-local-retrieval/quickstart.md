# Quickstart Validation Guide: F008 — Large PDFs & Local Retrieval

**Feature**: [spec.md](spec.md) · **Contract**: [retrieval-api.md](contracts/retrieval-api.md) · **Data Model**: [data-model.md](data-model.md)

## Prerequisites

- .NET SDK pinned in `global.json` (zero new NuGet packages; FTS5 is compiled into the existing `Microsoft.EntityFrameworkCore.Sqlite` / `SQLitePCLRaw.lib.e_sqlite3` binaries for `linux-x64` and `osx-arm64`).
- Playwright browsers installed (`scripts/install-browsers.sh`) for real Chromium and Firefox browser journeys.
- Automated tests use isolated temporary workspaces (`TemporaryWorkspace`) and `FakeChatService` — never run against personal research data.

## Automated Verification

```sh
scripts/check.sh T001 T002 ...   # targeted vertical slices during development
dotnet build LexScholar.sln -c Release --no-restore -warnaserror
dotnet test --solution LexScholar.sln --configuration Release
```

## End-to-End Researcher Validation Scenarios

### 1. Local Diacritic-Insensitive Search, Jump-to-Page & Image-Only Flagging (SC-001, SC-002)

1. Start LexScholar on a clean workspace (`http://127.0.0.1:5000`), create two research projects (Project A and Project B).
2. Import a multi-page Portuguese PDF containing accented terms (e.g., `Constituição`, `indenização`, `"danos morais"`) into the shared library and associate it with Project A.
3. Import an image-only / unreadable PDF fixture (no text layer) and associate it with Project A.
4. Open **Buscar**, select scope **Neste projeto** (Project A), and search for `constituicao`, `"danos morais"`, `indeniz*`, and punctuation-heavy legal queries such as `art. 5º lei 14.133/2021`.
5. Verify:
   - Ranked matches return highlighted excerpts and exact 1-based physical page numbers.
   - Clicking a result's page link opens `/api/documents/{id}/content#page={N}` in a new browser tab (`_blank`/`noopener`).
   - Coverage disclosure explicitly reports the image-only PDF's unreadable page count in Brazilian Portuguese with a clear no-OCR notice (including when a query returns zero hits).
   - Switching to Project B hides Project A's document; switching scope to **Biblioteca** finds it across the shared library.
   - Zero external network requests occur during indexing or searching.

### 2. Large (>100-Page) PDF Search-to-Summarize & Regeneration (SC-003)

1. Import a >100-page PDF (e.g., 120 pages, with distinctive content on pages 105, 110, and 118) and associate it with Project A.
2. Open the document in Project A and verify the summary panel explains in Portuguese that PDFs over 100 pages require selecting up to 100 pages.
3. Search inside this document (or enter a range such as `105, 110, 118` or `100-120`), select the matching pages, and click **Resumir páginas selecionadas**.
4. Verify:
   - With a cloud provider (F013), the native confirmation dialog discloses the provider, host, model, and selected page count before sending; cancelling sends nothing.
   - With a local loopback provider (Ollama), no off-machine confirmation dialog is shown.
   - The resulting Brazilian Portuguese summary cites **only** physical pages from the sent subset (`105`, `110`, `118`), citation links point to `#page=105` etc., and a clear partial-coverage banner shows exact covered pages out of 120.
   - Selecting `> 100` pages, `0` pages, out-of-range pages, or only unreadable pages is rejected locally with an actionable Portuguese error and sends zero requests to the provider.
   - Regenerating with feedback keeps the saved summary intact during progress, defaults to the selected/covered pages, requires fresh consent for cloud providers, and supports non-destructive cancellation.

### 3. Startup Backfill, F002 Deletion Cleanup, Export & Privacy Hygiene (SC-004, SC-005)

1. On a workspace with pre-existing PDFs lacking index rows (simulating upgrade from `0.6.0`), restart LexScholar and verify HTTP serving starts immediately while background backfill indexes every document (`GET /api/retrieval/status` converges to `pendingDocuments = 0`).
2. Permanently delete an indexed PDF through F002 library deletion (`Biblioteca` -> delete selection):
   - Verify deletion fences any active indexing, removes all `DocumentIndexStates` and `DocumentPages` rows via `ON DELETE CASCADE`, clears `DocumentPagesFts` postings cleanly (`integrity-check`), and returns zero search hits for terms from the deleted PDF.
3. Export the library ZIP (`POST /api/library/export`) and verify:
   - Original PDFs (`pdf/<id>.pdf`) and saved partial summaries (`manifest.json` + `summaries/<project>/<document>.txt`) are included cleanly.
   - Zero derived search-index dumps or duplicated page-text entries appear in the ZIP.
4. Confirm zero PDF text or search excerpts appear in host logs and that all flows work identically in both Chromium and Firefox on Linux (x86-64) and macOS (ARM64).
