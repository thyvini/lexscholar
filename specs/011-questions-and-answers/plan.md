# Implementation Plan: Grounded Questions and Answers (F011)

**Branch**: `011-questions-and-answers` (integrates into `release/0.9.0`) | **Date**: 2026-12-14 | **Spec**: [spec.md](spec.md)
**Input**: Feature specification from `specs/011-questions-and-answers/spec.md`

## Summary

F011 delivers single-turn, citation-grounded Questions and Answers (**Perguntas**) across LexScholar's three existing scopes (`Projeto ativo`, `Documento`, `Biblioteca`) by composing F008's local FTS5 retrieval port (`LexScholar.Application/Retrieval.fs`) with F013's configured AI provider (`SummaryProviderAccess.Vault` + `ChatCompletions.complete`). Every cloud Q&A request pauses for explicit confirmation showing the provider, host, model, and the exact filenames and physical page numbers of the locally retrieved passages about to leave the machine (while local loopback endpoints skip off-machine confirmation). Returned answers are strictly parsed against 1-based supplied passage indices so fabricated or out-of-scope citations can never become clickable links. Completed Q&A entries are persisted locally in SQLite (`QaEntries` table, migration `20261214000000_QaEntries`), preserve truthfulness when cited PDFs are removed or deleted, support confirmed deletion, and are included in F002 `LibraryExport` ZIP archives (`manifest.json` `"questions"` + UTF-8 `questions/{entryId:D}.md` files).

## Technical Context

**Language/Version**: F# on .NET 10 (pinned in `global.json`)  
**Primary Dependencies**: ASP.NET Core (`LexScholar.Server`), Bolero/Elmish WebAssembly (`LexScholar.Client`), EF Core + SQLite (`LexScholar.Infrastructure`), F008 `Retrieval.Store` + F013 `SummaryProviderAccess.Vault` + `ChatCompletions.complete` (zero new NuGet packages)  
**Storage**: SQLite (`QaEntries` table via EF Core migration `20261214000000_QaEntries`; no FK to `LibraryDocuments` so library deletion never cascades into history; nullable `ProjectId` FK `ON DELETE CASCADE` to `ResearchProjects(Id)`)  
**Testing**: xUnit v3 (`Domain.Tests`, `Application.Tests`, `Client.Tests`, `Server.Tests`, `Browser.Tests` with Playwright Chromium + Firefox), `scripts/check.sh`  
**Target Platform**: Linux x86-64 (`ubuntu-24.04`) and macOS ARM64 (`macos-15`), Chromium & Firefox  
**Project Type**: Local single-researcher web application (loopback ASP.NET Core host + WASM client)  
**Performance Goals**: Zero-evidence short-circuit in < 2s with zero outbound AI calls; local passage retrieval and preview response in < 1s on typical workspaces  
**Constraints**: Loopback-only host, Origin + CSRF antiforgery on all unsafe routes, `Cache-Control: no-store` on all Q&A responses, zero logging of questions/passages/answers, zero raw HTML rendering, strict Google Docs isolation, `>= 1` PDF library-export gate preserved  
**Scale/Scope**: Single researcher; 10 vertical slices (`T001`–`T010`), zero new dependencies

## Constitution Check

*GATE: Must pass before Phase 0 research. Re-check after Phase 1 design.*

- **Principle I (Academic Integrity & Verifiable Evidence)**: PASS — Answers are grounded exclusively in locally retrieved PDF pages; AI returns 1-based passage indices resolved strictly against the supplied `(DocumentId, PageNumber)` list so fabricated or out-of-scope citations are mathematically impossible to render as clickable links. Zero-match queries short-circuit with explicit insufficient-evidence disclosure; partial/pending/failed/image-only index coverage is disclosed in Portuguese; historical citations dynamically reflect `available`, `unassociated`, or `document_deleted`.
- **Principle II (Privacy & User Control)**: PASS — Retrieval runs 100% locally. Every cloud Q&A request requires explicit per-question confirmation disclosing provider, host, model, and exact filenames + page numbers of the passages leaving the machine (local loopback endpoints proceed without off-machine confirmation). Persisted Q&A entries are inspectable, deletable with explicit confirmation, and exported in `LibraryExport` ZIP archives (`manifest.json` + `questions/{id}.md`). Questions, passages, and answers are never logged; Google Docs are never accessed.
- **Principle III (Human Oversight of Generated Content)**: PASS — Every generated or saved Q&A entry renders with an explicit Brazilian Portuguese AI-assistance notice and full provenance (`providerLabel`, `serviceHost`, `model`, `scope`, `createdUtc`, inspected passage/document counts), clearly separated from researcher-authored F010 notes in both the UI and `LibraryExport` (`README.txt`, `manifest.json`, `questions/` vs `notes/`).
- **Principle IV (Testability & Reproducibility)**: PASS — Every slice ships with unit/contract/lifecycle/browser tests tagged `Trait("Task", "Txxx")` covering positive grounding, zero-match short-circuit, fabricated-citation stripping, partial/image-only coverage, cloud confirmation preview, local auto-proceed, cancellation/provider-change fencing, deletion resilience, and export integrity in Chromium and Firefox.
- **Principle V (Simplicity & Incremental Development)**: PASS — Single-turn Q&A reusing F008's `Retrieval.Store`, F013's `SummaryProviderAccess.Vault` + `ChatCompletions.complete`, and F010's `CitationStatus` / `LibraryExport` patterns; zero new NuGet packages; 10 clean vertical slices (`T001`–`T010`).
- **Principle VI (Requirements vs. Implementation)**: PASS — `spec.md` stays technology-agnostic; all technology and protocol choices (1-based passage-index JSON grounding, multi-term FTS5 fallback over `Retrieval.Store`, `QaEntries` schema, `POST /api/questions/ask` two-step `409 confirmation_required` preview) are documented in `research.md`, `data-model.md`, and `contracts/http-api.yaml`.

*Post-Design Re-Check*: All 6 principles remain PASS with zero exceptions or constitution amendments needed.

## Project Structure

### Documentation (this feature)

```text
specs/011-questions-and-answers/
├── spec.md
├── plan.md
├── research.md
├── data-model.md
├── quickstart.md
├── checklists/
│   └── requirements.md
├── contracts/
│   └── http-api.yaml
└── evidence/
    └── t001..t010-*.md
```

### Source Code (repository root)

```text
src/
├── LexScholar.Domain/
│   └── Questions.fs                         # T001: QuestionText, QuestionQuery, EvidenceSelection, QaPrompt, QaResponseParser, QaEntry types
├── LexScholar.Application/
│   └── Questions.fs                         # T002: Capability-based prepareEvidence, ask, listEntries, findEntry, deleteEntry
├── LexScholar.Infrastructure/
│   ├── Migrations/QaEntries.fs              # T003: 20261214000000_QaEntries migration
│   ├── WorkspaceDb.fs                       # T003: QaEntryRow DbSet + model config
│   ├── WorkspaceDbModelSnapshot.fs          # T003: Updated EF snapshot
│   ├── QaEntryRepository.fs                 # T003: Fail-closed version=1 codec + scoped SQLite CRUD
│   ├── LibraryExportSnapshot.fs             # T007: WAL-consistent QaEntries snapshot
│   └── LibraryExport.fs                     # T007: manifest.json "questions" + questions/{id}.md + README.txt
├── LexScholar.Server/
│   ├── QuestionsEndpoints.fs                # T004: /api/questions, /api/questions/{id}, /api/questions/ask
│   └── Endpoints.fs                         # T004: Map QuestionsEndpoints
└── LexScholar.Client/
    ├── Texts.fs                             # T005, T009: Portuguese Q&A copy + updated export description
    ├── FailureTexts.fs                      # T005: Portuguese Q&A error mapping
    ├── Questions.fs                         # T005: Pure Elmish Q&A state machine
    ├── QuestionsView.fs                     # T006: Dedicated Bolero Perguntas view + cloud preview dialog
    ├── App.fs                               # T006, T009: Thin QuestionsApi + Msg.QuestionsMsg seam + refresh hooks
    └── wwwroot/app.css                      # T006: Scoped Q&A workspace styles

tests/
├── LexScholar.Domain.Tests/
│   └── QuestionsDomainTests.fs              # T001
├── LexScholar.Application.Tests/
│   └── QuestionsWorkflowTests.fs            # T002
├── LexScholar.Client.Tests/
│   └── QuestionsStateTests.fs               # T005
├── LexScholar.Server.Tests/
│   ├── QaEntryRepositoryTests.fs            # T003
│   ├── QuestionsContractTests.fs            # T004
│   ├── LibraryExportQaTests.fs              # T007
│   └── QuestionsLifecycleExportTests.fs     # T008
└── LexScholar.Browser.Tests/
    └── QuestionsJourneyTests.fs             # T006 (US1), T009 (US2)
```

## Complexity Tracking

No constitution violations or extra abstractions. All new modules follow existing LexScholar vertical-slice boundaries and reuse F008, F010, and F013 primitives directly.
