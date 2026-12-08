# Data Model: Read-Only Google Docs (F007)

**Feature**: [spec.md](spec.md) · **Plan**: [plan.md](plan.md)

## 1. SQLite Schema (`workspace.sqlite`)

New migration: `src/LexScholar.Infrastructure/Migrations/ProjectGoogleDocs.fs` (`Migration("20261208000000_ProjectGoogleDocs")`).

### `ProjectGoogleDocs`

Stores at most one linked Google Doc reference per research project (Q1 = A). Stores **no** Google Doc title, tabs, or text (Q2 = C). Excluded from `LibraryExport`.

| Column | SQL Type | Constraints | Notes |
|---|---|---|---|
| `ProjectId` | `TEXT` | `NOT NULL PRIMARY KEY`, `FOREIGN KEY (ProjectId) REFERENCES ResearchProjects (Id) ON DELETE CASCADE` | Canonical lowercase hyphenated GUID (`D` format via `CanonicalGuidConverter`). Enforces <= 1 linked Doc per project. |
| `DocumentId` | `TEXT` | `NOT NULL` | Validated Google Doc ID (`1..128` chars, `[A-Za-z0-9_-]+`). |
| `LinkedUtc` | `TEXT` | `NOT NULL` | Round-trip UTC ISO-8601 timestamp (`UtcDateTimeOffsetConverter`). |

## 2. Owner-Only Credential File (`<DataDirectory>/google-docs-auth.json`)

Mode `0600` (`UnixFileMode.UserRead ||| UnixFileMode.UserWrite`), written atomically via temp file + fsync + `File.Move`. Excluded from `LibraryExport`. Malformed or invalid JSON/schema files are deleted and treated as unconfigured; stale `google-docs-auth.json.*.tmp` files are cleaned up on read/delete.

```json
{
  "version": 1,
  "clientId": "1234567890-abc.apps.googleusercontent.com",
  "clientSecret": "GOCSPX-...",
  "tokens": {
    "accessToken": "ya29....",
    "refreshToken": "1//0g...",
    "expiresAtUtc": "2026-12-08T18:00:00.0000000Z",
    "scope": "https://www.googleapis.com/auth/documents.readonly"
  }
}
```

### Field Rules
- `version`: integer, MUST equal `1`.
- `clientId`: required non-empty trimmed string, `1..256` chars, no control characters or whitespace.
- `clientSecret`: required non-empty trimmed string, `1..512` chars, no control characters or whitespace.
- `tokens`: optional object (or `null`/omitted when OAuth client is saved before connecting, or after `invalid_grant` clears expired tokens):
  - `accessToken`: required non-empty string, `<= 8192` chars, no control characters.
  - `refreshToken`: required non-empty string, `<= 8192` chars, no control characters.
  - `expiresAtUtc`: required UTC ISO-8601 `DateTimeOffset`.
  - `scope`: required string containing the exact whitespace-separated token `https://www.googleapis.com/auth/documents.readonly`.

## 3. Domain Types (`src/LexScholar.Domain/GoogleDocs.fs`)

- `GoogleOAuthClientConfig`: `{ ClientId: string; ClientSecret: string }`
- `GoogleTokens`: `{ AccessToken: string; RefreshToken: string; ExpiresAtUtc: DateTimeOffset; Scope: string }`
- `GoogleDocsAuthRecord`: `{ Client: GoogleOAuthClientConfig; Tokens: GoogleTokens option }`
- `GoogleDocsConnectionStatus` (safe API projection — zero secrets): `{ ClientConfigured: bool; ClientId: string option; Connected: bool }`
- `ProjectGoogleDocLink`: `{ ProjectId: Guid; DocumentId: string; LinkedUtc: DateTimeOffset }`
  - Canonical URL helper: `https://docs.google.com/document/d/{DocumentId}/edit`
- `GoogleDocBlock` (transient in-memory only):
  - `Heading of level: int * text: string` (level `1..6`)
  - `Paragraph of text: string`
  - `ListItem of nestingLevel: int * text: string` (`nestingLevel >= 0`)
  - `Table of rows: string list list`
- `GoogleDocTab` (transient in-memory only): `{ TabId: string; Title: string; Blocks: GoogleDocBlock list; ChildTabs: GoogleDocTab list }`
- `GoogleDocContent` (transient in-memory only): `{ DocumentId: string; Title: string; Url: string; ReadAtUtc: DateTimeOffset; Tabs: GoogleDocTab list }`

## 4. State Transitions

### Google Connection Lifecycle
1. **Unconfigured** (`google-docs-auth.json` absent) -> `PUT /api/google/client` -> **ClientConfigured / Disconnected** (`tokens = None`). Updating `PUT /api/google/client` with the exact same `clientId` (case-sensitive) keeps existing `tokens` (and retains the saved `clientSecret` when `clientSecret` is blank/omitted); changing `clientId` requires a non-empty `clientSecret`, cancels active reads, and clears any existing `tokens`.
2. **ClientConfigured** -> `POST /api/google/connect` -> creates in-memory `PendingAuth` (`state`, `codeVerifier`, `redirectUri`, 10-minute TTL) -> redirects browser to Google consent.
3. **PendingAuth** -> `GET /api/google/callback`:
   - `error=access_denied` -> consumes `PendingAuth`, redirects `/?google=denied`, no tokens saved.
   - Valid `code` + `state` -> exchanges code + verifier -> checks `documents.readonly` scope + `refresh_token` -> saves `tokens` -> **Connected**, redirects `/?google=connected`.
   - Invalid/expired `state` or exchange failure -> consumes/ignores `PendingAuth`, redirects `/?google=failed`.
4. **Connected** -> `POST .../google-doc/read`:
   - If `ExpiresAtUtc <= now + 5 min` -> silent refresh via `refreshToken`; if Google returns `invalid_grant`, clears `tokens` (keeping `client`) -> **ClientConfigured / Disconnected**, returns `401 google_auth_expired`.
5. **ClientConfigured or Connected** -> `DELETE /api/google/connection`:
   - Clears `PendingAuth`, cancels all active `ReadRun`s, best-effort calls Google revoke on `refreshToken` (if present), deletes `google-docs-auth.json` -> **Unconfigured**.

### Project Link Lifecycle
1. **Unlinked** -> `PUT /api/projects/{projectId}/google-doc` (`{ url }`) -> extracts `DocumentId` locally -> upserts `ProjectGoogleDocs` -> **Linked** (no external call).
2. **Linked** -> `POST /api/projects/{projectId}/google-doc/read` -> fetches live in-memory `GoogleDocContent` (never saved to disk).
3. **Linked** -> `PUT /api/projects/{projectId}/google-doc` with a new URL -> replaces `DocumentId` and `LinkedUtc`.
4. **Linked** -> `DELETE /api/projects/{projectId}/google-doc` -> deletes row from `ProjectGoogleDocs` (idempotent `204`) -> **Unlinked**.
