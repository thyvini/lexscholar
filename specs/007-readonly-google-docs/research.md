# Research & Design Decisions: Read-Only Google Docs (F007)

**Feature**: [spec.md](spec.md) · **Discovery Input**: [s001-google-docs.md](../../docs/discovery/s001-google-docs.md)

## R1. Google OAuth 2.0 Flow for Local Single-Researcher Installs

- **Decision**: Use Google's installed/desktop OAuth 2.0 Authorization Code flow with **PKCE (`S256`)**, fresh single-use cryptographic **`state`** (10-minute TTL, held in memory only), loopback redirect URI `http://127.0.0.1:<port>/api/google/callback`, `access_type=offline`, `prompt=consent`, and the sole scope `https://www.googleapis.com/auth/documents.readonly`. The researcher supplies their own Google Cloud Desktop OAuth `ClientId` and `ClientSecret` locally in-app (Q3 = A).
- **Rationale**: Grounded in S001 (`docs/discovery/s001-google-docs.md`): `documents.readonly` is the only Google scope that grants read-only Docs access without write permissions (`drive.file` permits edits). Requiring the researcher's own Desktop OAuth client preserves LexScholar's zero-hosted-server local model and avoids sharing or verifying a third-party Google Cloud project. Including `prompt=consent` + `access_type=offline` ensures Google returns a refresh token on connection so routine refreshes work without repeated consent while the grant remains valid.
- **Alternatives considered**:
  - Bundled LexScholar-owned OAuth client: rejected (requires owning/verifying a public Google Cloud project and managing sensitive-scope verification/100-user cap).
  - `drive.file` scope: rejected because it permits editing authorized files, violating F007's strict read-only boundary.
  - External OAuth NuGet libraries (`Google.Apis.Auth`): rejected under Principle V; .NET 10 BCL (`HttpClient`, `SHA256`, `RandomNumberGenerator`, `JsonDocument`) implements the exact 3 endpoints (`token`, `revoke`, `documents.get`) in ~200 lines with full control over `AllowAutoRedirect = false`, response size caps, and secret redaction.

## R2. Credential Storage, Expiry, and Disconnect Semantics

- **Decision**: Store OAuth client credentials and optional tokens together in one atomic owner-only (`0600`) file `<DataDirectory>/google-docs-auth.json` (`version: 1`), using `FileMode.CreateNew` + `UnixCreateMode = 0600` + flush + atomic `File.Move`, matching `SummaryProviderStore.fs`.
  - **Explicit disconnect (`DELETE /api/google/connection`)**: cancels active Google Docs reads, performs best-effort `POST https://oauth2.googleapis.com/revoke` with the refresh token (if present), and **deletes `google-docs-auth.json` completely** so zero local Google credential files remain (SC-004).
  - **Automatic token expiration (`invalid_grant` on refresh or `401` after refresh)**: clears only the `tokens` field while preserving the saved `clientId`/`clientSecret` so the researcher can reconnect with one click after a 7-day Testing expiration without re-pasting their OAuth client secret.
- **Rationale**: Balances SC-004 ("disconnecting Google removes 100% of local Google credential files") with practical usability under Google's 7-day External/Testing token expiration documented in S001.
- **Alternatives considered**:
  - Keeping `clientId`/`clientSecret` on disk after explicit disconnect: rejected because SC-004 requires removing all local Google credential files on disconnect.
  - Deleting `clientId`/`clientSecret` on `invalid_grant`: rejected because it forces unnecessary re-entry of OAuth client config every 7 days in Testing mode.

## R3. Local URL Parsing & In-Memory Multi-Tab Document Reading

- **Decision**:
  - Extract `documentId` strictly locally from pasted URLs matching `https://docs.google.com/document/d/{id}` or `https://docs.google.com/document/u/{n}/d/{id}` (ignoring trailing `/edit`, `/view`, `/preview`, query parameters, and fragments; rejecting userinfo, non-HTTPS, non-`docs.google.com` hosts, Sheets/Slides/Drive URLs, and invalid ID characters outside `[A-Za-z0-9_-]{1,128}`).
  - Persist ONLY `(ProjectId, DocumentId, LinkedUtc)` in a dedicated `ProjectGoogleDocs` SQLite table (`ProjectId` PK with `ON DELETE CASCADE` to `ResearchProjects`), enforcing at most one linked manuscript per project (Q1 = A) and zero persisted Google Doc text (Q2 = C).
  - Fetch content strictly on demand via `GET https://docs.googleapis.com/v1/documents/{documentId}?includeTabsContent=true` with a 10 MB bounded response cap, 30-second timeout, and `AllowAutoRedirect = false`. Recursively walk `tabs` and nested `childTabs` in order (falling back to top-level `body` if `tabs` is absent), extracting headings (`HEADING_1`–`HEADING_6`), paragraphs, list items (`bullet.nestingLevel`), and table cells as plain text blocks.
- **Rationale**: Directly implements S001's findings (`includeTabsContent=true` is mandatory because a bare GET returns only the first tab) and Q2 = C (zero manuscript text on disk, zero ZIP export schema churn, zero stale local copies).
- **Alternatives considered**:
  - Local SQLite text snapshot: rejected per Q2 = C.
  - Storing Google Doc title in SQLite: rejected so not even private manuscript titles persist on disk when Q2 = C mandates zero document content on disk.
  - Rendering HTML returned by Google Drive export (`export?format=html`): rejected because it requires Drive scopes and introduces HTML sanitization risk; structured Docs JSON rendered as plain Bolero `text` nodes eliminates XSS completely.

## R4. Loopback Callback & Host Security Compatibility

- **Decision**: Map the OAuth callback at `GET /api/google/callback` (same loopback origin `http://127.0.0.1:<port>`, safe `GET` method, single-use `state` verified against in-memory `PendingAuth`, immediately redirecting to `/?google=connected|denied|failed`).
- **Rationale**: `HostSecurity.fs` enforces loopback `Host` on all requests and Origin + CSRF on unsafe (`POST`/`PUT`/`PATCH`/`DELETE`) requests. Because `GET /api/google/callback` is a safe `GET` navigated by Google's consent redirect and validated by single-use cryptographic `state` + PKCE `verifier`, it works cleanly with existing `HostSecurity` without weakening any security check. `Program.fs` already filters `Microsoft.AspNetCore.Hosting.Diagnostics` to `LogLevel.Warning`, ensuring callback query strings (`code`, `state`) are never written to host logs.
- **Alternatives considered**:
  - Starting a separate temporary loopback HTTP listener on a random port: rejected as unnecessary complexity when LexScholar already listens exclusively on `127.0.0.1:<port>` (and Google Desktop OAuth explicitly supports loopback `http://127.0.0.1:<port>` redirect URIs on any port).

## R5. Deterministic Testing & Fake Google Handler

- **Decision**: Inject an optional Google `HttpMessageHandler` (`GoogleDocsEndpoints.GoogleHttpHandler` wrapper type in DI, distinct from F013's `HttpMessageHandler` for `FakeChatService` so tests can inject both independently!) backed by `FakeGoogleDocsService.fs` routing by host (`oauth2.googleapis.com` for `/token` & `/revoke`, `docs.googleapis.com` for `/v1/documents/{id}`).
- **Rationale**: Using a distinct wrapper type (`GoogleDocsEndpoints.GoogleHttpHandler`) avoids any DI collision with F013's summary `HttpMessageHandler` and enables tests to verify simultaneously that reading a Google Doc issues **zero** requests to `FakeChatService` (FR-012 / SC-002).
- **Alternatives considered**:
  - Reusing the bare `HttpMessageHandler` DI registration: rejected because `SummaryEndpoints` already registers `FakeChatService` as `HttpMessageHandler`.
