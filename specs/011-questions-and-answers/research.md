# Technology & Architecture Research: Grounded Questions and Answers (F011)

**Feature**: `011-questions-and-answers` | **Date**: 2026-12-14

## 1. Local Evidence Retrieval for Natural-Language Questions

- **Decision**: Extract meaningful search terms from natural-language Portuguese/English questions in `Domain/Questions.fs` (`QuestionQuery.extractTerms`: strips punctuation and common stop words, keeps tokens `>= 2` chars, preserves numeric/legal tokens like `14.133`, deduplicates preserving order, caps at 8 terms). `Application/Questions.fs` queries F008's `Retrieval.Store.Search` without modifying F008: first an AND query over up to 6 extracted terms; if fewer than `maxPassages` (12) hits return and multiple terms exist, runs individual-term `Retrieval.Store.Search` calls (up to 8 terms), merges by `(DocumentId, PageNumber)` ranking by `(matchedTermCount DESC, bestRank ASC, DocumentId ASC, PageNumber ASC)`, then loads full page text via `Retrieval.Store.GetPageTexts` and applies deterministic `EvidenceSelection.selectPassages` (`maxPassages = 12`, `maxCharacters = 24_000`, `maxPassageCharacters = 2_500`).
- **Rationale**: F008's `RetrievalQuery.parse` builds an FTS5 AND query, which is ideal for keyword search but returns zero hits for natural-language questions containing stop words ("Qual é o prazo para recurso?"). Reusing `Retrieval.Store` directly honors F008's F011-ready port contract, keeps F008 untouched, excludes pending-deletion documents automatically, and produces deterministic evidence ordering.
- **Alternatives considered**:
  - Adding an OR-query mode to `RetrievalRepository.fs` — rejected as unnecessary churn to F008 when <= 8 local SQLite FTS5 lookups complete in a few milliseconds.
  - Embedding/vector search — rejected per Constitution Principle V (no new runtime dependencies or models needed when F008 FTS5 is already built and verified).

## 2. Strict Citation Grounding & Anti-Fabrication Protocol

- **Decision**: Prompt the AI provider (`QaPrompt.buildMessages`) with numbered evidence blocks `[1]`, `[2]`, ..., `[N]` (each labeled with its filename and physical page number) and instruct it to return a JSON object `{ "insufficientEvidence": boolean, "points": [ { "text": string, "passages": [int] } ] }` in Brazilian Portuguese. `QaResponseParser.parse` parses the JSON (stripping optional markdown code fences), maps each 1-based index `k` strictly to `suppliedPassages[k - 1]`, drops any out-of-range/duplicate/non-integer indices while recording `DroppedCitationsCount`, and treats unparseable or empty responses as `ServiceError.UnusableResponse`.
- **Rationale**: Asking an LLM to echo 36-character GUIDs and page numbers is error-prone and invites hallucinated page numbers. Restricting model output to 1-based passage indices makes it mathematically impossible for a fabricated document or out-of-scope page to ever pass validation or become a clickable link (Constitution Principle I).
- **Alternatives considered**:
  - Free-text regex parsing `[doc.pdf, p. 4]` — rejected because filenames can contain commas/brackets and models frequently hallucinate page numbers not in the supplied passages.

## 3. Per-Question Cloud Confirmation with Exact Passage Preview

- **Decision**: Reuse `SummaryProviderAccess.prepareSend vault true confirmSend ct` (`isRegeneration = true` forces `AwaitingConfirmation` on every cloud send when `confirmSend = false`, auto-proceeds for `ServiceLocation.Local`, and registers a `SendRun` linked cancellation token cancelled on provider save/remove). `POST /api/questions/ask` with `confirmSend = false` retrieves evidence locally first:
  1. If zero passages match → returns `200 OK` `{ "outcome": "no_evidence", "coverage": ... }` with zero AI calls and nothing saved.
  2. If provider is not configured → returns `503 summary_not_configured`.
  3. If provider is cloud and `confirmSend = false` → returns `409 confirmation_required` carrying `providerLabel`, `serviceHost`, `model`, `coverage`, and `passages: [{ documentId, fileName, pageNumber }]`.
  4. If provider is local OR `confirmSend = true` → when `confirmSend = true` on a cloud provider, restricts the outbound evidence strictly to the caller-supplied `approvedPassages` (`(documentId, pageNumber)` list from the preview, re-verifying each is still indexed, in-scope, and not pending deletion; returns `409 confirmation_required` with fresh passages if `approvedPassages` is missing/empty or changed/unavailable), calls `ChatCompletions.complete` under `SendRun.Token`, parses & verifies citations, persists the `QaEntry` under `LibraryCoordination.Mutation` (only if not cancelled), and returns `201 Created`.
- **Rationale**: Matches the owner's Q2 choice verbatim while reusing F013's single-lock `Vault`, `SendRun` cancellation, and `409 confirmation_required` contract shape (already familiar from F008 subset summarization and F006 regeneration) without adding a separate server-side preview cache or token store.
- **Alternatives considered**:
  - Separate `POST /api/questions/preview` endpoint with server-side preview tokens — rejected per Constitution Principle V (extra stateful TTL table/cache for single-researcher use; deterministic re-retrieval on confirm with pending-deletion re-check is simpler and always fresh).

## 4. SQLite Persistence & Deletion Resilience

- **Decision**: Add migration `20261214000000_QaEntries` creating `QaEntries` with `Id (TEXT PK)`, `ScopeKind (TEXT: "library" | "project" | "document")`, `ProjectId (TEXT NULL, FK -> ResearchProjects(Id) ON DELETE CASCADE)`, `DocumentId (TEXT NULL, NO FK)`, `ScopeDocumentFileName (TEXT NULL)`, `Question (TEXT)`, `PayloadJson (TEXT, version = 1 fail-closed codec for points, citations, insufficientEvidence, droppedCitationsCount, coverage, provenance)`, and `CreatedUtc (TEXT ISO-8601)`.
- **Rationale**: Mirrors F010's proven `ProjectNotes` pattern — no FK to `LibraryDocuments` guarantees permanent library deletion never fails or destroys saved Q&A history, while `ProjectId ON DELETE CASCADE` cleanly removes project-scoped Q&A when a project is deleted at the storage level. Dynamic citation status (`available`, `unassociated` for project-scoped citations whose PDF was removed from that project while still in the library, `document_deleted` when absent from `LibraryDocuments`) is computed on every read and export.
- **Alternatives considered**:
  - Normalized child tables (`QaPoints`, `QaCitations`) — rejected per Constitution Principle V; a single row per immutable Q&A entry with a versioned fail-closed JSON payload matches `DocumentSummaries` and `ProjectNotes` and keeps WAL export snapshots simple and atomic.

## 5. LibraryExport Integration

- **Decision**: Extend `LibraryExportSnapshot.fs` and `LibraryExport.fs` inside the existing single deferred WAL read transaction (unioning `QaEntries.ProjectId` into exported projects alongside `ProjectNotes` so project-scoped Q&A entries remain resolvable even when a project has zero associated PDFs):
  - Add `"questions"` array to `manifest.json` sorted deterministically by `(createdUtc, id)` with scope, question, provenance, coverage, `insufficientEvidence`, `droppedCitationsCount`, `markdownPath: "questions/{id:D}.md"`, and resolved citations (`documentId`, `originalFileName`, `pageNumber`, `status`, `pdfPath`).
  - Write UTF-8 (no BOM) `questions/{entryId:D}.md` files (UUID-only paths — untrusted question text never becomes a filename) containing an explicit AI-assistance header, provenance, question, grounded points with citation labels/status, and coverage disclosure.
  - Update `README.txt` to distinguish AI-generated Q&A entries (`questions/`) from AI document summaries (`summaries/`) and researcher-authored notes (`notes/`).
  - Preserve the existing `>= 1` library PDF (`EmptyLibrary`) export gate.
- **Rationale**: Consistent with F002 and F010 export invariants; fail-closed on malformed `PayloadJson` (`InvalidDataException`).
