# Tasks: Grounded Questions and Answers (F011)

**Input**: Design documents from `/specs/011-questions-and-answers/`
**Prerequisites**: `plan.md`, `spec.md`, `research.md`, `data-model.md`, `contracts/http-api.yaml`, `quickstart.md`
**Active Release Branch**: `release/0.9.0`

**Conventions**:
- Vertical slices: each task delivers one behavior with its own tests tagged `Trait("Task", "Txxx")` (RED → GREEN), evidence in `specs/011-questions-and-answers/evidence/txxx-<topic>.md`, and its own PR against `release/0.9.0`.
- `[P]` marks tasks whose file lists do not overlap and can run in parallel once their listed prerequisites merge.

---

## Phase 2: Foundational (Shared Domain, Application & SQLite Storage)

**Purpose**: Core pure rules, capability-based Q&A workflows over F008's `Retrieval.Store`, and SQLite `QaEntries` persistence that both US1 and US2 depend on.

- [x] **T001** Create pure Q&A domain rules (`QuestionText`, `QuestionQuery.extractTerms`, `EvidenceSelection.selectPassages`, `QaPrompt.buildMessages`, `QaResponseParser.parse` strict 1-based passage-index citation verifier, `QaEntry`/`QaCitation` types & URL helpers) in `src/LexScholar.Domain/Questions.fs` (register in `src/LexScholar.Domain/LexScholar.Domain.fsproj`) with unit tests (`Trait("Task", "T001")`) in `tests/LexScholar.Domain.Tests/QuestionsDomainTests.fs` (register in `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`). ([evidence](evidence/t001-domain.md))
  - *Covers*: FR-001, FR-003, FR-007, FR-008, SC-002.

- [x] **T002** Create capability-based Q&A application workflows (`prepareEvidence` multi-term retrieval + coverage snapshot + pending-deletion exclusion + `NoEvidence` short-circuit, `ask`, `listEntries`, `findEntry`, `deleteEntry`, dynamic `Available | Unassociated | DocumentDeleted` citation resolution) in `src/LexScholar.Application/Questions.fs` (register in `src/LexScholar.Application/LexScholar.Application.fsproj`) with unit tests (`Trait("Task", "T002")`) in `tests/LexScholar.Application.Tests/QuestionsWorkflowTests.fs` (register in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`). *(Depends on T001)* ([evidence](evidence/t002-application.md))
  - *Covers*: FR-002, FR-003, FR-004, FR-008, FR-010, FR-011, SC-002, SC-003.

- [x] **T003** Add SQLite `QaEntries` persistence: migration `20261214000000_QaEntries` in `src/LexScholar.Infrastructure/Migrations/QaEntries.fs`, `QaEntryRow` in `src/LexScholar.Infrastructure/WorkspaceDb.fs`, updated `src/LexScholar.Infrastructure/WorkspaceDbModelSnapshot.fs`, and fail-closed `version = 1` repository in `src/LexScholar.Infrastructure/QaEntryRepository.fs` (register in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`), with repository and migration tests (`Trait("Task", "T003")`) in `tests/LexScholar.Server.Tests/QaEntryRepositoryTests.fs` (register in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`) and existing migration snapshot checks. *(Depends on T002)* ([evidence](evidence/t003-storage.md))
  - *Covers*: FR-010, FR-011.

**Checkpoint**: Domain rules, application workflows, and SQLite persistence are complete and verified.

---

## Phase 3: User Story 1 — Ask a grounded question with off-machine passage preview and verified citations (Priority: P1) 🎯 MVP

**Goal**: Researcher can ask single-turn grounded questions in Brazilian Portuguese across Active Project, Single Document, or Shared Library scopes, inspect exact filenames and page numbers in a cloud confirmation dialog (or proceed directly on local endpoints), view verified clickable `#page={N}` citations with AI-assistance notice and provenance, see no-evidence short-circuiting and partial index coverage disclosures, and cancel cleanly.

**Independent Test**: On a workspace with indexed PDFs and a configured provider, ask a question in **Perguntas**, verify cloud confirmation preview lists exact filenames and page numbers, cancel and confirm, verify Brazilian Portuguese grounded answer and clickable `_blank`/`noopener` `#page={N}` links, verify zero-match short-circuit makes zero outbound AI requests, and verify unconfigured-provider CTA and cancellation.

- [x] **T004** [P] [US1] Implement Q&A HTTP endpoints (`GET /api/questions`, `GET /api/questions/{entryId:guid}`, `DELETE /api/questions/{entryId:guid}`, `POST /api/questions/ask` with 16 KiB cap, `Cache-Control: no-store`, CSRF/Origin enforcement, `200 no_evidence` short-circuit, `503 summary_not_configured`, `409 confirmation_required` with exact `passages` preview, strict `approvedPassages` verification on cloud `confirmSend = true`, `SummaryProviderAccess.prepareSend` `SendRun` cancellation, `ChatCompletions.complete`, `LibraryCoordination.Mutation` persistence, and zero content logging) in `src/LexScholar.Server/QuestionsEndpoints.fs` and register in `src/LexScholar.Server/Endpoints.fs` + `src/LexScholar.Server/LexScholar.Server.fsproj`, with contract & security tests (`Trait("Task", "T004")`) in `tests/LexScholar.Server.Tests/QuestionsContractTests.fs` (register in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`). *(Depends on T003)* ([evidence](evidence/t004-endpoints.md))
  - *Covers*: FR-001..FR-010, FR-013, FR-014, SC-002, SC-003, SC-004.

- [x] **T005** [P] [US1] Implement pure Elmish Q&A client state machine (`Scope`, `QuestionDraft`, `History`, `SelectedEntry`, `ConfirmationPreview` with exact filenames/pages, `NoEvidence`, `Busy`/cancel, request-counter stale-response discard, project/provider reset, inline delete confirmation) in `src/LexScholar.Client/Questions.fs` (register in `src/LexScholar.Client/LexScholar.Client.fsproj`) plus Brazilian Portuguese copy and failure mappings in `src/LexScholar.Client/Texts.fs` and `src/LexScholar.Client/FailureTexts.fs`, with fast Elmish state tests (`Trait("Task", "T005")`) in `tests/LexScholar.Client.Tests/QuestionsStateTests.fs` (register in `tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj`). *(Depends on T001; can run in parallel with T002–T004)* ([evidence](evidence/t005-client-state.md))
  - *Covers*: FR-001, FR-004, FR-005, FR-006, FR-009, FR-010, FR-013.

- [x] **T006** [US1] Implement modular **Perguntas** view (`src/LexScholar.Client/QuestionsView.fs`, register in `src/LexScholar.Client/LexScholar.Client.fsproj`) with zero-raw-HTML rendering, scope selector, cloud passage-preview confirmation dialog, AI-assistance provenance card, clickable `_blank`/`noopener` `#page={N}` citations, partial coverage disclosure, and unconfigured-provider CTA; wire thin `QuestionsApi` / `Msg.QuestionsMsg` / `AbortController` seam in `src/LexScholar.Client/App.fs` and scoped styles in `src/LexScholar.Client/wwwroot/app.css`; add US1 Chromium+Firefox browser journeys (`Trait("Task", "T006")`) in `tests/LexScholar.Browser.Tests/QuestionsJourneyTests.fs` (register in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`). *(Depends on T004, T005)* ([evidence](evidence/t006-client-us1.md))
  - *Covers*: FR-001..FR-010, FR-013, SC-001..SC-005.

**Checkpoint**: User Story 1 (MVP) is independently functional and verified end-to-end in both browsers.

---

## Phase 4: User Story 2 — Persist, review, delete, and export grounded Q&A history cleanly as sources change (Priority: P2)

**Goal**: Saved Q&A entries survive reloads and source PDF changes (`unassociated` / `document_deleted`), cascade cleanly with project deletion, delete individually with confirmation, and export completely in F002 `LibraryExport` ZIP archives (`manifest.json` `"questions"` + `questions/{entryId}.md` + `README.txt`).

**Independent Test**: Verify persisted Q&A history across reload, source PDF removal (`unassociated` clickable), permanent library deletion (`document_deleted` non-clickable, deletion succeeds), project cascade deletion, confirmed Q&A entry deletion, Google Docs isolation, zero-content logging, and `LibraryExport` ZIP contents in both server integration tests and Chromium+Firefox browser journeys.

- [x] **T007** [P] [US2] Extend `LibraryExport` to include saved Q&A entries: load `QaEntries` (and union `QaEntries.ProjectId` into exported projects) inside the single WAL deferred read transaction in `src/LexScholar.Infrastructure/LibraryExportSnapshot.fs`, emit additive `manifest.json` `"questions"` (sorted by `(createdUtc, id)` with resolved citation status/`pdfPath` and provenance), write UTF-8 no-BOM `questions/{entryId:D}.md` files (UUID-only paths), and update `README.txt` to distinguish AI-generated Q&A from summaries and researcher-authored notes in `src/LexScholar.Infrastructure/LibraryExport.fs` (preserving the `>= 1` PDF `EmptyLibrary` gate); add tests (`Trait("Task", "T007")`) in `tests/LexScholar.Server.Tests/LibraryExportQaTests.fs` (register in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`) and update existing export contract assertions if needed. *(Depends on T003; can run in parallel with T004)* ([evidence](evidence/t007-export.md))
  - *Covers*: FR-012, SC-005.

- [x] **T008** [P] [US2] Add server lifecycle, deletion-resilience, Google Docs isolation, local-endpoint auto-proceed, and zero-content-logging integration tests (`Trait("Task", "T008")`) in `tests/LexScholar.Server.Tests/QuestionsLifecycleExportTests.fs` (register in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`). *(Depends on T004, T007; can run in parallel with T006)* ([evidence](evidence/t008-lifecycle-export.md))
  - *Covers*: FR-002, FR-006, FR-011, FR-012, FR-014, SC-004, SC-005.

- [x] **T009** [US2] Update Brazilian Portuguese export copy in `src/LexScholar.Client/Texts.fs` (and existing `tests/LexScholar.Browser.Tests/LibraryExportJourneyTests.fs` if copy assertions change), wire automatic Q&A history refresh on project/document/library changes in `src/LexScholar.Client/App.fs`, and add US2 Chromium+Firefox browser journeys (reload persistence, scope switching, confirmed deletion, `unassociated`/`document_deleted` badges, image-only partial coverage disclosure, provider change cancelling in-flight Q&A, export ZIP verification) (`Trait("Task", "T009")`) in `tests/LexScholar.Browser.Tests/QuestionsJourneyTests.fs`. *(Depends on T006, T007, T008)* ([evidence](evidence/t009-client-us2.md))
  - *Covers*: FR-009..FR-013, SC-005.

---

## Phase 5: Polish & Documentation Reconciliation

- [x] **T010** Reconcile user-facing and agent documentation (`docs/local-workspace.md`, `docs/specification-index.md`, `docs/agents/codebase.md`, `docs/product/vision-roadmap.md`, `AGENTS.md` active release branch → `release/0.9.0`), record quickstart & CI verification mapping in `specs/011-questions-and-answers/evidence/t010-docs-quickstart.md`, and tick completed tasks in `specs/011-questions-and-answers/tasks.md`. *(Depends on T009)* ([evidence](evidence/t010-docs-quickstart.md))
  - *Covers*: Constitution Principles II, IV, VI and AGENTS.md feature-completion reconciliation.

---

## Dependencies & Execution Waves

- **Wave 1**: `T001` (Domain)
- **Wave 2 (Parallel)**: `T002` (Application) || `T005` (Client Elmish State + Texts)
- **Wave 3**: `T003` (Infrastructure SQLite Migration + Repository)
- **Wave 4 (Parallel)**: `T004` (Server HTTP Endpoints) || `T007` (LibraryExport Integration)
- **Wave 5 (Parallel)**: `T006` (Client View + US1 Browser Journeys) || `T008` (Server Lifecycle/Security/Export Tests)
- **Wave 6**: `T009` (US2 Browser Journeys + Export Copy + App Refresh Hooks)
- **Wave 7**: `T010` (Docs & Quickstart Reconciliation)
