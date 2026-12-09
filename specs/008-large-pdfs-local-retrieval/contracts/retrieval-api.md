# HTTP Contract: Large PDFs & Local Retrieval (F008)

**Feature**: [spec.md](../spec.md) · **Data Model**: [data-model.md](../data-model.md)

All routes are served exclusively on loopback (`127.0.0.1`) under `HostSecurity`. Every unsafe request (`POST`, `PUT`, `DELETE`) requires a valid same-origin `Origin` header and `X-CSRF-TOKEN` (obtained from `GET /api/antiforgery`). Local retrieval routes perform **zero external network calls** and never write search queries, PDF page text, or search excerpts to host logs.

---

## 1. Local Retrieval & Indexing Routes (US1)

### `GET /api/retrieval/search`

Searches indexed PDF pages locally using SQLite FTS5 (`unicode61 remove_diacritics 2`), ranked by BM25 relevance with deterministic tie-breakers (`documentId ASC, pageNumber ASC`). Always excludes documents with an unfinished deletion item (`DeletionItems.Status <> 'deleted'`).

- **Query Parameters**:
  - `q` *(required)*: search query string, trimmed `1..500` characters, producing `1..20` searchable clauses (plain terms, `"quoted phrases"`, optional trailing `*` prefix on tokens of `>= 2` alphanumeric characters).
  - `scope` *(optional, default `"library"`)*: `"library" | "project" | "document"`.
  - `projectId` *(required when `scope=project`, forbidden/ignored otherwise)*: GUID of an existing research project.
  - `documentId` *(required when `scope=document`, forbidden/ignored otherwise)*: GUID of an existing non-pending-deletion library document.
  - `limit` *(optional, default `20`)*: integer `1..100`.
  - `offset` *(optional, default `0`)*: integer `0..10000`.
- **200 OK**:
```json
{
  "query": "constituicao \"danos morais\"",
  "scope": "project",
  "projectId": "11111111-1111-1111-1111-111111111111",
  "documentId": null,
  "totalHits": 3,
  "limit": 20,
  "offset": 0,
  "hits": [
    {
      "documentId": "22222222-2222-2222-2222-222222222222",
      "originalFileName": "recurso-stf-450p.pdf",
      "pageCount": 450,
      "pageNumber": 142,
      "contentUrl": "/api/documents/22222222-2222-2222-2222-222222222222/content",
      "pageUrl": "/api/documents/22222222-2222-2222-2222-222222222222/content#page=142",
      "score": -4.218,
      "snippet": [
        { "text": "…nos termos da ", "isMatch": false },
        { "text": "Constituição", "isMatch": true },
        { "text": " Federal, cabe reparação por ", "isMatch": false },
        { "text": "danos morais", "isMatch": true },
        { "text": "…", "isMatch": false }
      ]
    }
  ],
  "coverage": {
    "totalDocuments": 4,
    "indexedDocuments": 3,
    "pendingDocuments": 1,
    "failedDocuments": 0,
    "unreadablePages": 32,
    "documentsWithUnreadablePages": 2,
    "fullyUnreadableDocuments": 1
  }
}
```
  - `snippet` is always a structured list of plain-text segments (`text`, `isMatch`), never raw HTML.
  - `pageNumber` is always the 1-based physical PDF page number.
  - `coverage` is always returned even when `hits` is empty, so the UI can explicitly disclose pending indexing or image-only/unreadable pages (no OCR).
- **Error Responses** (`application/problem+json`):
  - `400` `invalid_query` — `reason`: `"empty_query" | "query_too_long" | "no_searchable_terms" | "too_many_clauses"`.
  - `400` `invalid_scope` — unknown `scope`, or missing/malformed `projectId` (for `scope=project`) / `documentId` (for `scope=document`).
  - `400` `invalid_pagination` — `limit` outside `1..100` or `offset` outside `0..10000` or non-integer.
  - `404` `project_not_found` — `scope=project` with an unknown `projectId`.
  - `404` `document_not_found` — `scope=document` with an unknown or pending-deletion `documentId`.

---

### `GET /api/retrieval/status`

Returns index coverage metadata for a scope without running a search query (used for indexing progress indicators and image-only disclosures).

- **Query Parameters**:
  - `scope` *(optional, default `"library"`)*: `"library" | "project" | "document"`.
  - `projectId` *(required when `scope=project`)*.
  - `documentId` *(required when `scope=document`)*.
- **200 OK**:
```json
{
  "scope": "library",
  "projectId": null,
  "documentId": null,
  "coverage": {
    "totalDocuments": 5,
    "indexedDocuments": 4,
    "pendingDocuments": 1,
    "failedDocuments": 0,
    "unreadablePages": 30,
    "documentsWithUnreadablePages": 1,
    "fullyUnreadableDocuments": 1
  }
}
```
- **Error Responses**: `400 invalid_scope`, `404 project_not_found`, `404 document_not_found`.

---

### `GET /api/documents/{documentId:guid}/index`

Returns detailed local indexing status and exact unreadable (image-only) physical page numbers for a single library document.

- **200 OK**:
```json
{
  "documentId": "22222222-2222-2222-2222-222222222222",
  "status": "indexed",
  "errorCode": null,
  "totalPages": 450,
  "indexedPages": 450,
  "readablePages": 448,
  "unreadablePages": 2,
  "unreadablePageNumbers": [144, 450],
  "updatedUtc": "2026-12-09T18:00:00.0000000Z"
}
```
  - When a document has not yet been indexed (no `DocumentIndexStates` row yet), returns `200 OK` with `"status": "pending"`, `"indexedPages": 0`, `"readablePages": 0`, `"unreadablePages": 0`, `"unreadablePageNumbers": []`, `"updatedUtc": null`.
  - When `status` is `"failed"`, `"errorCode"` is `"document_unavailable"` or `"extraction_failed"` (never raw exceptions or file paths).
- **404 Not Found** (`code: "document_not_found"`): unknown or pending-deletion `documentId`.

---

### `POST /api/retrieval/reindex`

Requires same-origin `Origin` and `X-CSRF-TOKEN`. Re-enqueues pending, missing, outdated (`IndexVersion < 1`), or failed non-pending-deletion documents for local background indexing (optionally narrowed to a single `documentId`). Performs zero external network calls.

- **Request Body** *(optional, 4 KiB cap; empty body or `{}` re-enqueues all failed/pending/missing documents)*:
```json
{
  "documentId": "22222222-2222-2222-2222-222222222222"
}
```
- **202 Accepted**:
```json
{
  "enqueued": 1
}
```
- **Error Responses**:
  - `400` `invalid_request` — malformed JSON, invalid GUID, or oversized body (`> 4096` bytes).
  - `404` `document_not_found` — specified `documentId` does not exist or is pending deletion.

---

## 2. Large-PDF Summary & Regeneration Extensions (US2)

Extends the existing summary endpoints in `src/LexScholar.Server/SummaryEndpoints.fs` in a **100% backward-compatible** manner. Existing Host/Origin, `X-CSRF-TOKEN`, 16 KiB body cap, F013 provider/consent rules, background job registry (`SummaryJobs`), and stored summary schema (`DocumentSummaries` v1) remain intact.

### `POST /api/projects/{projectId:guid}/documents/{documentId:guid}/summary`
### `POST /api/projects/{projectId:guid}/documents/{documentId:guid}/summary/regenerate`

- **Request Body** (existing 16 KiB cap):
```json
{
  "confirmSend": false,
  "instruction": "Foque nos argumentos constitucionais.",
  "selectedPages": [105, 110, 118]
}
```
  - `confirmSend` *(optional bool, default `false`)*: existing F013 off-machine confirmation rule (once per cloud `(endpoint, model)` for ordinary summaries; required on every cloud regeneration; skipped for local loopback providers).
  - `instruction` *(optional string, `<= 2000` chars)*: existing F006 optional focus instruction.
  - `selectedPages` *(optional integer array or `null`)*:
    - **Omitted or `null`**: exact existing whole-document behavior — extracts pages `1..PageCount` if `PageCount <= 100`, or rejects with `422 too_many_pages` if `PageCount > 100`.
    - **Provided array**: validated via `PageSelection.validate`:
      - Must be a JSON array of integers (otherwise `400 invalid_page_selection`, `reason: "invalid_selection_format"`).
      - Must contain at least 1 page (otherwise `400 invalid_page_selection`, `reason: "empty_selection"`).
      - Deduplicated and sorted ascending; must contain at most `100` unique pages (otherwise `400 invalid_page_selection`, `reason: "too_many_selected_pages"`).
      - Every page number must satisfy `1 <= page <= document.PageCount` (otherwise `400 invalid_page_selection`, `reason: "page_out_of_range"`).
      - Allowed on **any** associated PDF up to `ImportLimits.MaxPages` (including >100-page PDFs!).
- **Validation & Processing Order**:
  1. Oversized body (`> 16384` bytes) or invalid `instruction` -> `400 invalid_instruction` (preserves existing `SummaryContractTests`).
  2. Structurally invalid `selectedPages` (non-array, non-integer element, empty array, or `> 100` unique pages) -> `400 invalid_page_selection`.
  3. Existing running/finished job short-circuit (for non-regenerate requests), admission cancellation check, provider configured check (`503 summary_not_configured`), association/document existence checks (`404 not_found` / `404 document_not_found`).
  4. Range check of `selectedPages` against `document.PageCount` -> `400 invalid_page_selection` (`reason: "page_out_of_range"`).
  5. Verified PDF extraction (`PdfText.extractPages` when `selectedPages = None`, or `PdfText.extractSelectedPages` when `selectedPages = Some pages`) -> `503 document_unavailable` or `422 too_many_pages` (when `selectedPages = None` and `PageCount > 100`).
  6. Readability check (`Summaries.readability`) -> `422 no_text` or `422 not_enough_text` (nothing sent off-machine).
  7. Provider preparation (`SummaryProviderAccess.prepareSend`):
     - When cloud confirmation is required, returns existing `409 confirmation_required` ProblemDetails with `providerLabel`, `serviceHost`, `model`, plus optional `selectedPageCount` (integer count of readable selected pages whose text is about to leave the machine, i.e., `readable.Readable.Length`, present when `selectedPages` was provided; omitted/null for whole-document sends).
  8. Background job runs `Summarize.summarizeWithInstruction` over the extracted `ReadablePages` (retaining exact physical 1-based `PageText.Number`), validates citations strictly against sent physical pages, and persists `StoredSummary` (`version: 1`) where `pagesCovered` and `unreadablePages` hold the exact physical pages from the selection.
- **202 Accepted / 200 OK**: exact existing `SummaryState` JSON shape (`status: "running" | "finished" | "failed"`, `summary.pagesCovered`, `summary.unreadablePages`, `summary.points`, etc.).
- **Error Responses**:
  - `400` `invalid_instruction` — existing rule (instruction > 2000 chars, non-string, or body > 16 KiB).
  - `400` `invalid_page_selection` — `extensions.reason`: `"empty_selection" | "too_many_selected_pages" | "page_out_of_range" | "invalid_selection_format"`. Nothing was sent.
  - `409` `confirmation_required` — existing fields (`providerLabel`, `serviceHost`, `model`) plus optional `selectedPageCount`. Nothing was sent.
  - `422` `too_many_pages` — preserved when `selectedPages` is omitted on a PDF with `> 100` pages.
  - `422` `no_text` / `422` `not_enough_text` — selected pages contain no readable text or fewer than 200 readable characters. Nothing was sent.
  - `503` `document_unavailable` / `503` `summary_not_configured` / `404` `not_found` / `404` `document_not_found` / `404` `no_summary` / `409` `cancelled` — unchanged.
