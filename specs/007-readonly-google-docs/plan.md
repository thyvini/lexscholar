# Implementation Plan: Read-Only Google Docs (F007)

**Branch**: `007-readonly-google-docs` (release branch `release/0.6.0`) | **Date**: 2026-12-08 | **Spec**: [spec.md](spec.md)

**Input**: Feature specification from `/specs/007-readonly-google-docs/spec.md` and discovery spike `/docs/discovery/s001-google-docs.md` (`$16g`).

## Summary

Add strictly read-only Google Docs manuscript viewing to LexScholar without altering existing PDF library or AI summary workflows:
- Each research project can link **at most one** Google Doc ("Manuscrito do projeto") by pasting its Google Docs URL; LexScholar extracts and persists only the canonical document ID (`ProjectGoogleDocs` SQLite table).
- Document content (title, recursive `tabs` / `childTabs`, headings, paragraphs, lists, tables) is fetched **strictly in memory on demand** via `GET https://docs.googleapis.com/v1/documents/{documentId}?includeTabsContent=true` and **never persisted to disk** or sent to any AI summary service.
- The researcher configures their own **Google Cloud Desktop OAuth Client ID and Client Secret** locally in-app (owner-only `0600` `<DataDirectory>/google-docs-auth.json`), reviews a clear Brazilian Portuguese scope disclosure before consenting, connects via loopback OAuth 2.0 + PKCE `S256` + `state` requesting only `https://www.googleapis.com/auth/documents.readonly`, refreshes tokens transparently while valid, and can unlink a project's Doc or disconnect + best-effort revoke Google access cleanly.

## Technical Context

**Language/Version**: F# on .NET 10 (`global.json` pinned SDK)

**Primary Dependencies**: Existing repo dependencies only (ASP.NET Core, Bolero/Elmish WebAssembly, EF Core SQLite, .NET BCL `System.Net.Http` / `System.Security.Cryptography` / `System.Text.Json`). Zero new NuGet packages.

**Storage**:
- SQLite (`workspace.sqlite`): new `ProjectGoogleDocs` table (`ProjectId` PK + FK `ON DELETE CASCADE` to `ResearchProjects`, `DocumentId`, `LinkedUtc`) — stores link metadata only, zero document text.
- Local filesystem: atomic owner-only (`0600`) `<DataDirectory>/google-docs-auth.json` (`version: 1`) holding the researcher's Desktop OAuth client credentials and optional OAuth tokens. Excluded from `LibraryExport` ZIP archives.

**Testing**: xUnit v3 (`Domain.Tests`, `Application.Tests`, `Infrastructure.Tests`, `Server.Tests`, `Browser.Tests` Elmish `*StateTests.fs` + Playwright Chromium/Firefox `*JourneyTests.fs`) with deterministic in-process `FakeGoogleDocsService` (`HttpMessageHandler`).

**Target Platform**: Linux (x86-64) and macOS (Apple Silicon / ARM64) with Chromium and Firefox.

**Project Type**: Local single-researcher ASP.NET Core + Bolero WebAssembly web application.

**Performance Goals**: Local URL validation and link save complete immediately with zero external network calls; explicit on-demand read returns parsed multi-tab content within normal network latency with a bounded 30-second HTTP timeout and 10 MB response cap.

**Constraints**:
- Loopback-only binding (`127.0.0.1`), Host/Origin + antiforgery (`X-CSRF-TOKEN`) on all unsafe routes.
- `AllowAutoRedirect = false` on all outgoing Google OAuth and Docs HTTP handlers.
- Strict read-only scope (`https://www.googleapis.com/auth/documents.readonly`), zero Drive list/search, zero document writes, zero link-following inside documents, zero AI summary provider calls.
- Zero tokens, client secrets, authorization codes, or document text in HTTP error responses, host logs, browser storage, disk snapshots, or library ZIP exports.

**Scale/Scope**: Single researcher, at most 1 linked Google Doc per research project, 2 user stories (US1 P1 connect/link/read/refresh; US2 P2 unlink/disconnect/revoke), 10 vertical-slice tasks (`T001`–`T010`).

## Constitution Check

*GATE: Checked pre-design and re-verified post-design.*

| Principle | Assessment | Design Enforcement |
|---|---|---|
| **I. Academic Integrity & Verifiable Evidence** | PASS | F007 performs zero AI generation or rewriting; renders original Google Doc text and tab structure faithfully read-only with a direct link to the source Doc. |
| **II. Privacy & User Control** | PASS | Self-configured local OAuth client (`0600`), explicit Portuguese disclosure of the broader `documents.readonly` scope before consent, zero manuscript text persisted to disk, strict isolation from AI summary providers, explicit unlink with confirmation, and disconnect that cancels active reads, deletes `google-docs-auth.json`, and sends best-effort Google revocation. |
| **III. Human Oversight** | PASS | Strictly read-only viewer; no automated edits, comments, or AI processing of the manuscript. |
| **IV. Testability & Reproducibility** | PASS | Every requirement has deterministic automated tests across Domain, Application, Infrastructure, Server, Elmish state, and real Chromium/Firefox browsers using `FakeGoogleDocsService`; live private Doc verification remains documented as the owner-operated S001 check. |
| **V. Simplicity & Incremental Development** | PASS | Zero new NuGet dependencies, 1 doc per project, in-memory reading (no snapshot schema or ZIP export changes), 10 vertical-slice tasks within the 10–15 task budget. |
| **VI. Requirements & Implementation Decisions** | PASS | `spec.md` remains technology-agnostic; all technology choices and tradeoffs are recorded in `research.md`. |

## Project Structure

### Documentation (this feature)

```text
specs/007-readonly-google-docs/
├── spec.md                     # Clarified requirements (Q1=A, Q2=C, Q3=A)
├── plan.md                     # This implementation plan
├── research.md                 # Technology & security decisions
├── data-model.md               # Entities, SQLite schema, 0600 credential file
├── quickstart.md               # End-to-end validation guide
├── contracts/
│   └── google-docs-api.md      # HTTP API & OAuth callback contract
├── checklists/
│   └── requirements.md         # Spec quality checklist (16/16 complete)
├── tasks.md                    # Actionable vertical-slice tasks (/speckit-tasks)
└── evidence/                   # Per-task verification records
```

### Source Code (repository root)

```text
src/
├── LexScholar.Domain/
│   └── GoogleDocs.fs                    # URL/ID extraction, PKCE S256, OAuth URL, validation, tab/block types
├── LexScholar.Application/
│   └── GoogleDocsAccess.fs              # Vault, PendingAuth, silent refresh, ReadRun cancellation, link workflows
├── LexScholar.Infrastructure/
│   ├── WorkspaceDb.fs                   # ProjectGoogleDocRow + DbSet/model configuration
│   ├── Migrations/
│   │   ├── ProjectGoogleDocs.fs         # 20261208000000_ProjectGoogleDocs migration
│   │   └── WorkspaceDbModelSnapshot.fs  # Updated EF snapshot
│   ├── ProjectGoogleDocRepository.fs    # SQLite find/save/delete for ProjectGoogleDocs
│   ├── GoogleDocsAuthStore.fs           # Atomic 0600 google-docs-auth.json read/save/delete
│   ├── GoogleOAuthClient.fs             # OAuth2 token exchange, refresh, revoke (no redirects, redacted)
│   └── GoogleDocsClient.fs              # Docs v1 GET ?includeTabsContent=true + recursive tab parser
├── LexScholar.Server/
│   ├── GoogleDocsEndpoints.fs           # /api/google/* and /api/projects/{id}/google-doc/* routes
│   └── Endpoints.fs                     # Map GoogleDocsEndpoints
└── LexScholar.Client/
    ├── GoogleDocs.fs                    # Pure Elmish state machine (connection, client setup, link, viewer)
    ├── Texts.fs                         # Portuguese Google Docs copy & scope disclosure
    ├── FailureTexts.fs                  # Portuguese Google Docs error mappings
    ├── App.fs                           # Top-bar Google Docs panel, sidebar Manuscrito, read-only tab viewer
    └── wwwroot/app.css                  # Minimal read-only manuscript & tab styles

tests/
├── LexScholar.Domain.Tests/GoogleDocsDomainTests.fs
├── LexScholar.Application.Tests/GoogleDocsAccessTests.fs
├── LexScholar.Infrastructure.Tests/
│   ├── ProjectGoogleDocRepositoryTests.fs
│   ├── GoogleDocsAuthStoreTests.fs
│   └── GoogleDocsClientsTests.fs
├── LexScholar.Server.Tests/
│   ├── FakeGoogleDocsService.fs
│   ├── TestHarness.fs                   # Optional googleHandler DI injection
│   └── GoogleDocsContractTests.fs
└── LexScholar.Browser.Tests/
    ├── GoogleDocsStateTests.fs
    └── GoogleDocsJourneyTests.fs
```

**Structure Decision**: Follows LexScholar's existing 5-project functional-first architecture (`Domain <- Application <- Infrastructure <- Server`, `Client -> Domain`) with no new projects or external packages.

## Complexity Tracking

No Constitution violations. All choices stay within the simplest design satisfying F007's clarified requirements.
