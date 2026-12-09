---

description: "Dependency-ordered vertical-slice task list for F007 — Read-Only Google Docs"
---

# Tasks: Read-Only Google Docs (F007)

**Input**: Design documents from `specs/007-readonly-google-docs/`

**Prerequisites**: [plan.md](plan.md), [spec.md](spec.md), [research.md](research.md), [data-model.md](data-model.md), [contracts/google-docs-api.md](contracts/google-docs-api.md), [quickstart.md](quickstart.md)

**Tests**: Test-first (RED → GREEN) per `AGENTS.md`. Every task delivers one cohesive vertical slice with tests tagged `Trait("Task", "Txxx")` so every PR builds with `-warnaserror` and passes full dual-lane CI (`linux-x64` + `macos-arm64`) with zero skips.

**Organization**: Foundational pure domain, storage, HTTP clients, and vault coordination first (`T001`–`T004`), then User Story 1 MVP (`T005`–`T007`: connect, link, read multi-tab in memory, refresh), then User Story 2 (`T008`–`T009`: unlink, disconnect/revoke, live cancellation & zero-persistence/secret hygiene), and finally Polish/Docs (`T010`).

## Format: `[ID] [P?] [Story] Description`

- **[P]**: Can run in parallel (disjoint files, no incomplete dependencies)
- **[Story]**: Maps to user stories in `spec.md` (`[US1]`, `[US2]`)

---

## Phase 1 & 2: Foundational (Blocking Prerequisites)

**Purpose**: Pure domain rules, SQLite link metadata + owner-only `0600` OAuth credential storage, Google OAuth/Docs HTTP adapters, and single-lock Vault coordination (all additive — zero breakage to existing code).

- [x] T001 Implement pure Google Docs domain types and validation in `src/LexScholar.Domain/GoogleDocs.fs` (registered in `src/LexScholar.Domain/LexScholar.Domain.fsproj`): `GoogleOAuthClientConfig` (`ClientId` trimmed non-empty `1..256` chars with no whitespace or control chars; `ClientSecret` trimmed non-empty `1..512` chars with no whitespace or control chars; `validateClient` comparing `ClientId` case-sensitively, retaining saved `ClientSecret` when updating the exact same `ClientId` with a blank secret, and reporting `clientChanged: bool`), `GoogleTokens` (`AccessToken`/`RefreshToken` non-empty `<= 8192` chars with no control chars, UTC `ExpiresAtUtc`, `Scope`), `GoogleDocsAuthRecord`, `GoogleDocsConnectionStatus` (`ClientConfigured`, `ClientId option`, `Connected` — never containing secrets), `GoogleOAuth` (`readOnlyScope = "https://www.googleapis.com/auth/documents.readonly"`, PKCE `S256` `createPkce`/`challengeOf`, `authorizationUrl` including `response_type=code`, `access_type=offline`, `prompt=consent`, `code_challenge_method=S256`, `state`, `redirect_uri`, `hasReadOnlyScope` exact whitespace-token check, `needsRefresh` within 5 minutes of `ExpiresAtUtc`), `GoogleDocUrl.extractId` (accepting only `https://docs.google.com/document/d/{id}` or `/document/u/{n}/d/{id}` with no userinfo, canonical `DocumentId` `1..128` chars matching `[A-Za-z0-9_-]+`, canonical URL `https://docs.google.com/document/d/{id}/edit`, rejecting Sheets/Slides/Drive/non-HTTPS/malformed links with `EmptyUrl | UnsupportedUrl | InvalidDocumentId`), `ProjectGoogleDocLink`, `GoogleDocBlock` (`Heading of int * string | Paragraph of string | ListItem of int * string | Table of string list list`), `GoogleDocTab`, and `GoogleDocContent`; add unit tests in `tests/LexScholar.Domain.Tests/GoogleDocsDomainTests.fs` (registered in `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`). ([evidence](evidence/t001-domain-google-docs.md))

- [x] T002 Implement single-lock `GoogleDocsAccess.Vault` and link workflows in `src/LexScholar.Application/GoogleDocsAccess.fs` (registered in `src/LexScholar.Application/LexScholar.Application.fsproj`): capability records `GoogleAuthStore`, `GoogleOAuthClient`, `GoogleDocsApiClient`, `ProjectGoogleDocStore`; `getStatus`, `saveClientConfig` (same case-sensitive `ClientId` keeps existing tokens and retains saved secret when blank; changing `ClientId` cancels active reads and clears old tokens), `startAuthorization` (stores single-use in-memory `PendingAuth` with 10-minute TTL, PKCE verifier, `state`, loopback `redirectUri`), `completeAuthorization` (single-use `state` check, `access_denied -> ConsentDenied`, code exchange, `hasReadOnlyScope` + non-empty `refreshToken` verification), `readDocument` (transparent refresh when `needsRefresh`, `InvalidGrant` clearing only `Tokens` while preserving `Client` -> `AuthorizationExpired`, `ReadRun` linked cancellation token registered under lock and executed outside lock, single 401 refresh retry before returning `AuthorizationExpired`), `disconnect` (clears `PendingAuth`, cancels active `ReadRun`s, best-effort revokes refresh token, deletes `google-docs-auth.json`), and `getLink`/`linkDocument`/`unlinkDocument`; add unit tests in `tests/LexScholar.Application.Tests/GoogleDocsAccessTests.fs` (registered in `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`). ([evidence](evidence/t002-vault-google-docs.md))

- [x] T003 Add SQLite `ProjectGoogleDocs` table (`ProjectId TEXT NOT NULL PRIMARY KEY` FK to `ResearchProjects(Id) ON DELETE CASCADE`, `DocumentId TEXT NOT NULL`, `LinkedUtc TEXT NOT NULL` — link metadata only, zero document text) via `src/LexScholar.Infrastructure/Migrations/ProjectGoogleDocs.fs` (`Migration("20261208000000_ProjectGoogleDocs")`), update `src/LexScholar.Infrastructure/WorkspaceDb.fs` (`ProjectGoogleDocRow`) and `src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`, implement `src/LexScholar.Infrastructure/ProjectGoogleDocRepository.fs` (`find`, `save` upsert by `ProjectId`, `delete`, `storeFor`), implement atomic owner-only (`0600`) `<DataDirectory>/google-docs-auth.json` (`version: 1`) read/save/delete/storeFor with malformed-file deletion and `.tmp` cleanup in `src/LexScholar.Infrastructure/GoogleDocsAuthStore.fs` (registering all new files in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`), and add schema/repository/store tests in `tests/LexScholar.Infrastructure.Tests/ProjectGoogleDocRepositoryTests.fs` and `tests/LexScholar.Infrastructure.Tests/GoogleDocsAuthStoreTests.fs` (registered in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`). ([evidence](evidence/t003-storage-google-docs.md))

- [x] T004 Implement Google OAuth 2.0 and Docs v1 HTTP adapters in `src/LexScholar.Infrastructure/GoogleOAuthClient.fs` (`AllowAutoRedirect = false`, 1 MB cap, 30s timeout, `exchange` and `refresh` against `https://oauth2.googleapis.com/token` mapping `invalid_grant` to `InvalidGrant` and redacting secrets from any error, best-effort `revoke` against `https://oauth2.googleapis.com/revoke` returning `bool`, `clientFor`) and `src/LexScholar.Infrastructure/GoogleDocsClient.fs` (`AllowAutoRedirect = false`, 10 MB bounded response cap, 30s timeout, `GET https://docs.googleapis.com/v1/documents/{Uri.EscapeDataString documentId}?includeTabsContent=true` with `Authorization: Bearer {accessToken}`, recursive parser walking `tabs` and nested `childTabs` in order with fallback to top-level `body` extracting headings `1..6`, paragraphs, list items with `bullet.nestingLevel`, and tables, zero document-content logging, typed errors `Unauthorized | AccessDenied | NotFound | UnsupportedDocument | RateLimited | ServiceUnavailable`, `clientFor`), register in `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, and add adapter/parser tests in `tests/LexScholar.Infrastructure.Tests/GoogleDocsClientsTests.fs` (registered in `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`). ([evidence](evidence/t004-google-http-clients.md))

**Checkpoint**: Domain rules, SQLite link table, `0600` credential store, Google OAuth/Docs HTTP adapters, and single-lock Vault coordination are verified in `Domain.Tests`, `Application.Tests`, and `Infrastructure.Tests`.

---

## Phase 3: User Story 1 - Connect Google read-only and read a linked Google Doc in a project (Priority: P1) 🎯 MVP

**Goal**: Deliver in-app Desktop OAuth client setup, Portuguese read-only scope disclosure before consent, loopback OAuth connection + silent refresh, single Google Doc linking per project, and live in-memory multi-tab read-only viewing with **Atualizar** and safe new-tab link.

**Independent Test**: On a fresh workspace with a project, configure Desktop OAuth client credentials, review the Portuguese scope disclosure, connect read-only via loopback callback (testing both denied and granted consent), paste a Google Docs URL into the project, open **Manuscrito** to read top-level and nested child tabs in memory, click **Atualizar** to pick up upstream edits (including silent token refresh), and verify `invalid_grant` clears stale tokens while preserving the link and OAuth client for quick reconnection.

- [x] T005 [P] [US1] Implement `src/LexScholar.Server/GoogleDocsEndpoints.fs` (`GoogleHttpHandler` DI wrapper distinct from F013's summary `HttpMessageHandler`, `Cache-Control: no-store` on all `/api/google/*` and `.../google-doc/read` responses, `redirect_uri` derived from `http://127.0.0.1:{context.Connection.LocalPort}/api/google/callback`, `GET /api/google/connection`, `PUT /api/google/client` with 16 KiB body cap, `POST /api/google/connect`, `GET /api/google/callback` redirecting to `/?google=connected|denied|failed`, `DELETE /api/google/connection`, `GET /api/projects/{projectId:guid}/google-doc`, `PUT /api/projects/{projectId:guid}/google-doc` with 4 KiB body cap, `POST /api/projects/{projectId:guid}/google-doc/read`, `DELETE /api/projects/{projectId:guid}/google-doc`, enforcing Host/Origin + CSRF on all unsafe routes and never returning secrets), map in `src/LexScholar.Server/Endpoints.fs` and register in `src/LexScholar.Server/LexScholar.Server.fsproj`, add optional `googleHandler` parameter to `TestHarness.Start` in `tests/LexScholar.Server.Tests/TestHarness.fs`, create `tests/LexScholar.Server.Tests/FakeGoogleDocsService.fs` (routing `oauth2.googleapis.com` `/token`, `/revoke` and `docs.googleapis.com` `/v1/documents/{id}` with `Reply | Status | WaitUntilCancelled | Hold` and `Waiting`/`Cancelled`/`Release()` handshakes), and add US1 HTTP contract tests in `tests/LexScholar.Server.Tests/GoogleDocsContractTests.fs` (registered in `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`). ([evidence](evidence/t005-server-google-docs.md))

- [x] T006 [P] [US1] Implement pure Elmish Google Docs state machine in `src/LexScholar.Client/GoogleDocs.fs` (connection panel open/closed, client ID/secret draft with `Busy` guards and wiping unsaved secret on close, one-time `/?google=connected|denied|failed` return notice, active project link metadata, link URL draft with local `GoogleDocUrl.extractId` validation, opening the linked **Manuscrito** triggers on-demand in-memory read when connected while clearing in-memory `GoogleDocContent` immediately on project change, view close, unlink, or disconnect, selected tab ID navigation across nested tabs, **Atualizar** reload guard, inline unlink confirmation state, and disconnect/revocation notice), add Brazilian Portuguese copy and scope disclosure in `src/LexScholar.Client/Texts.fs` and error mappings in `src/LexScholar.Client/FailureTexts.fs`, register in `src/LexScholar.Client/LexScholar.Client.fsproj`, and add fast Elmish state tests in `tests/LexScholar.Browser.Tests/GoogleDocsStateTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`). ([evidence](evidence/t006-client-google-docs-state.md))

- [x] T007 [US1] Wire F007 UI in `src/LexScholar.Client/App.fs` and `src/LexScholar.Client/wwwroot/app.css` (`GoogleDocsApi` HTTP client, top-bar **Google Docs** toggle/panel with Portuguese scope disclosure covering all 4 items of FR-001, `novalidate` OAuth client form, `/?google=` query stripping on startup, project sidebar **Manuscrito** section where opening a linked manuscript triggers on-demand in-memory read when connected or prompts to connect otherwise, main-area read-only manuscript view showing title, local last-read timestamp, **Atualizar**, safe `_blank`/`noopener` **Abrir no Google Docs** link, nested tab navigation, and plain-text Bolero rendering of headings/paragraphs/lists/tables with zero AI summary controls), link `FakeGoogleDocsService.fs` into `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`, and add US1 Chromium and Firefox journeys in `tests/LexScholar.Browser.Tests/GoogleDocsJourneyTests.fs` verifying scope disclosure, OAuth client save + secret non-echo, denied/granted OAuth callback round trip, URL validation, multi-tab + nested child-tab reading, reload/reopen on-demand read, **Atualizar** refresh, and `invalid_grant` expiry recovery. ([evidence](evidence/t007-ui-us1-journeys.md))

**Checkpoint**: User Story 1 (MVP) is complete and independently verifiable end-to-end across both browsers.

---

## Phase 4: User Story 2 - Unlink a Google Doc or disconnect and revoke Google access (Priority: P2)

**Goal**: Complete and harden confirmed unlinking, full disconnect with in-flight read cancellation and best-effort Google revocation (including unreachable-revocation Portuguese warning), zero disk persistence of Doc text, zero leakage into logs/responses/browser storage/ZIP exports, and strict isolation from AI summary providers.

**Independent Test**: Link and read a Google Doc, confirm unlink removes only the project link while keeping Google connected; then hold a Google Docs read in flight, click **Desconectar Google**, verify the active read cancels (`google_disconnected`), `google-docs-auth.json` is deleted, revocation is requested (with Portuguese manual-revocation warning when unreachable), zero Doc text exists on disk or in `POST /api/library/export` ZIP archives, zero secrets/text appear in logs or browser storage, and `FakeChatService` receives zero requests.

- [x] T008 [US2] Complete and verify confirmed unlink and disconnect/revoke flows across `src/LexScholar.Client/GoogleDocs.fs`, `src/LexScholar.Client/App.fs`, and `src/LexScholar.Server/GoogleDocsEndpoints.fs` (inline unlink confirmation preserving the Google connection, disconnect cancelling any held Google Docs read with `409 google_disconnected`, deleting `google-docs-auth.json`, showing distinct Portuguese notices for confirmed vs. unconfirmed remote revocation linking to Google account permissions), with dedicated contract tests in `tests/LexScholar.Server.Tests/GoogleDocsContractTests.fs` and Elmish state tests in `tests/LexScholar.Browser.Tests/GoogleDocsStateTests.fs`. ([evidence](evidence/t008-unlink-disconnect-revoke.md))

- [x] T009 [US2] Add end-to-end security, zero-persistence, export-exclusion, and AI-isolation verification in `tests/LexScholar.Server.Tests/GoogleDocsContractTests.fs` and a Chromium/Firefox US2 journey in `tests/LexScholar.Browser.Tests/GoogleDocsJourneyTests.fs` verifying: (1) zero manuscript text or title persisted anywhere in `workspace.sqlite` or the data directory after linking and reading, (2) zero `clientSecret`, `accessToken`, `refreshToken`, `code`, or manuscript text in HTTP responses, `CapturingProvider` host logs, `localStorage`/`sessionStorage`, DOM, or `POST /api/library/export` ZIP archives, (3) zero requests ever sent to `FakeChatService` during connect/link/read/refresh, and (4) live disconnect during a held read cancels cleanly and deletes `google-docs-auth.json`. ([evidence](evidence/t009-hygiene-isolation.md))

**Checkpoint**: Both User Story 1 and User Story 2 are complete, independently verified, and CI-green.

---

## Phase 5: Polish & Cross-Cutting Concerns

**Purpose**: Documentation reconciliation and final quickstart verification.

- [x] T010 Reconcile `docs/local-workspace.md`, `docs/specification-index.md`, `docs/agents/codebase.md`, and `AGENTS.md` (active release branch pointer), documenting `google-docs-auth.json` (`0600`), `ProjectGoogleDocs` metadata-only storage, in-memory read-only Google Docs reading, broader `documents.readonly` scope disclosure, disconnect/revocation behavior, and `GoogleDocs*` modules/routes; record final quickstart validation evidence against `specs/007-readonly-google-docs/quickstart.md` in `specs/007-readonly-google-docs/evidence/t010-docs-quickstart.md`. ([evidence](evidence/t010-docs-quickstart.md))

---

## Dependencies & Execution Order

### Phase Dependencies

- **Foundational (`T001` → `T002` → `T003` → `T004`)**: `T001` (Domain) → `T002` (Application `GoogleDocsAccess.Vault` & capability contracts) → `T003` (SQLite `ProjectGoogleDocs` + `0600` `GoogleDocsAuthStore`) → `T004` (`GoogleOAuthClient` + `GoogleDocsClient`, sequential with `T003` because both register files in `LexScholar.Infrastructure.fsproj`).
- **User Story 1 (`T005`, `T006` → `T007`)**:
  - `T005` (server endpoints + `FakeGoogleDocsService`) and `T006` (client `GoogleDocs.fs` Elmish state + `Texts`/`FailureTexts`) touch disjoint files and can run in parallel `[P]` after `T004`.
  - `T007` (UI wiring in `App.fs`/`app.css` + US1 Chromium/Firefox journeys) depends on `T005` and `T006`.
- **User Story 2 (`T008` → `T009`)**: Depends on `T007`; `T008` completes/tests unlink + disconnect/revocation and `T009` adds full zero-persistence/log/export/AI-isolation canaries and Chromium/Firefox US2 journey.
- **Polish (`T010`)**: Depends on `T008`–`T009`; docs-only PR exercising the fast CI path.

### Parallel Opportunities

```text
T001 (Domain GoogleDocs.fs)
 └── T002 (Application GoogleDocsAccess.Vault + capability contracts)
      └── T003 (SQLite ProjectGoogleDocs + 0600 GoogleDocsAuthStore)
           └── T004 (GoogleOAuthClient + GoogleDocsClient multi-tab parser)
                 ├── T005 [P] [US1] (Server GoogleDocsEndpoints + FakeGoogleDocsService)
                 └── T006 [P] [US1] (Client GoogleDocs Elmish + Texts/FailureTexts)
                       └── T007 [US1] (App.fs/app.css UI + US1 Chromium/Firefox journeys)
                             └── T008 [US2] (Unlink confirmation + Disconnect/Revoke)
                                   └── T009 [US2] (Zero-persistence, log/ZIP/storage hygiene & AI isolation)
                                         └── T010 (Docs reconciliation + quickstart evidence)
```

## Implementation Strategy

- **MVP First (`T001`–`T007`)**: Delivers full User Story 1 (in-app Desktop OAuth client config, Portuguese scope disclosure, loopback read-only OAuth connect, single Google Doc link per project, in-memory multi-tab viewer with refresh and expiry recovery).
- **Incremental US2 (`T008`–`T009`)**: Layers confirmed unlinking, full disconnect with live-read cancellation & revocation reporting, and comprehensive privacy/zero-persistence/AI-isolation verification.
- **Per-PR CI discipline**: Every task branches from and targets `release/0.6.0`, builds with `-warnaserror`, passes `scripts/check.sh <Txxx>`, dual-lane CI (`linux-x64` + `macos-arm64`), and `scripts/gpt-review.sh <pr> --post` before squash-merging.
