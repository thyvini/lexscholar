# HTTP Contract: Read-Only Google Docs (F007)

**Feature**: [spec.md](../spec.md) · **Data Model**: [data-model.md](../data-model.md)

All routes are served on loopback (`127.0.0.1`) under `HostSecurity`. Every `PUT`, `POST`, and `DELETE` route requires same-origin `Origin` header and valid `X-CSRF-TOKEN` (from `GET /api/antiforgery`). All `/api/google/*` responses and `POST /api/projects/{projectId}/google-doc/read` responses MUST include `Cache-Control: no-store` so browsers never disk-cache OAuth redirects, connection status, or private Google Doc text. No response ever returns `clientSecret`, `accessToken`, or `refreshToken`.

---

## 1. Google Connection & OAuth Routes

### `GET /api/google/connection`
Returns the workspace's Google Docs connection status (safe metadata only).

- **200 OK**:
```json
{
  "clientConfigured": true,
  "clientId": "1234567890-abc.apps.googleusercontent.com",
  "connected": true
}
```
When unconfigured: `{"clientConfigured": false, "clientId": null, "connected": false}`.

### `PUT /api/google/client`
Saves or updates the researcher's Google Cloud Desktop OAuth client credentials locally (16 KiB body cap, zero external network calls).

- **Request**:
```json
{
  "clientId": "1234567890-abc.apps.googleusercontent.com",
  "clientSecret": "GOCSPX-..."
}
```
  - When updating the **same** `clientId` while already configured, `clientSecret` may be omitted/blank to keep the saved secret (and existing tokens).
  - Changing `clientId` requires a non-empty `clientSecret`, cancels active reads, and clears any tokens issued for the previous client.
- **200 OK**: same shape as `GET /api/google/connection` (never echoes `clientSecret`).
- **400 Bad Request** (`application/problem+json`, `code: "invalid_google_client"`):
  - `reason`: `"missing_client_id" | "invalid_client_id" | "missing_client_secret" | "invalid_client_secret" | "invalid_request" | "request_too_large"`. Never echoes `clientSecret`.

### `POST /api/google/connect`
Starts a read-only Google OAuth 2.0 + PKCE `S256` authorization attempt.

- **200 OK**:
```json
{
  "authorizationUrl": "https://accounts.google.com/o/oauth2/v2/auth?..."
}
```
  - Query parameters strictly include: `client_id`, `redirect_uri=http://127.0.0.1:<port>/api/google/callback` (where `<port>` is derived from the server's actual bound `context.Connection.LocalPort`, never trusting an unchecked `Host` header or configured port `0`), `response_type=code`, `scope=https://www.googleapis.com/auth/documents.readonly`, `access_type=offline`, `prompt=consent`, `code_challenge`, `code_challenge_method=S256`, `state`.
- **409 Conflict** (`code: "google_client_not_configured"`): returned when `clientId`/`clientSecret` have not been saved yet.

### `GET /api/google/callback`
Loopback OAuth callback navigated by Google after consent. Always redirects (`302 Found`) back to the SPA root without logging query parameters:
- `/?google=connected` on successful exchange and scope verification.
- `/?google=denied` when Google returns `error=access_denied`.
- `/?google=failed` on invalid/expired `state`, missing `code`, scope mismatch, missing refresh token, or token-exchange failure.

### `DELETE /api/google/connection`
Cancels any active Google Docs reads, clears pending OAuth state, submits a best-effort revocation request for the refresh token to `https://oauth2.googleapis.com/revoke`, and deletes `<DataDirectory>/google-docs-auth.json` completely. Idempotent when already disconnected.

- **200 OK**:
```json
{
  "revoked": true
}
```
  - `revoked: false` when a token existed but Google's revocation endpoint did not acknowledge `200 OK` (local file is still deleted; UI advises checking Google account permissions).
  - `revoked: true` when revocation succeeded or no token existed to revoke.

---

## 2. Project Google Doc Link & On-Demand Read Routes

### `GET /api/projects/{projectId:guid}/google-doc`
Returns the project's linked Google Doc metadata (no external call).

- **200 OK**:
```json
{
  "linked": {
    "documentId": "1AbCdEfGhIjKlMnOpQrStUvWxYz",
    "url": "https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQrStUvWxYz/edit",
    "linkedUtc": "2026-12-08T17:30:00.0000000Z"
  }
}
```
  or `{"linked": null}` when no Google Doc is linked.
- **404 Not Found** (`code: "project_not_found"`): unknown `projectId`.

### `PUT /api/projects/{projectId:guid}/google-doc`
Validates a pasted Google Docs URL locally (4 KiB body cap, zero external calls), extracts `documentId`, and saves or replaces the project's single link.

- **Request**: `{"url": "https://docs.google.com/document/d/1AbCdEf.../edit?usp=sharing"}`
- **200 OK**: same shape as `GET /api/projects/{projectId}/google-doc`.
- **400 Bad Request** (`code: "invalid_google_doc_url"`): `reason`: `"empty_url" | "unsupported_url" | "invalid_document_id" | "invalid_request" | "request_too_large"`.
- **404 Not Found** (`code: "project_not_found"`): unknown `projectId`.

### `POST /api/projects/{projectId:guid}/google-doc/read`
Explicitly fetches the project's linked Google Doc live in memory from Google Docs (`GET https://docs.googleapis.com/v1/documents/{documentId}?includeTabsContent=true`). Never persists document content to disk.

- **200 OK**:
```json
{
  "documentId": "1AbCdEfGhIjKlMnOpQrStUvWxYz",
  "title": "Dissertação — Capítulo 1",
  "url": "https://docs.google.com/document/d/1AbCdEfGhIjKlMnOpQrStUvWxYz/edit",
  "readAtUtc": "2026-12-08T17:31:00.0000000Z",
  "tabs": [
    {
      "tabId": "t.0",
      "title": "Introdução",
      "blocks": [
        { "kind": "heading", "level": 1, "text": "Introdução" },
        { "kind": "paragraph", "text": "Texto do manuscrito." },
        { "kind": "listItem", "nestingLevel": 0, "text": "Primeiro item" },
        { "kind": "table", "rows": [["Coluna A", "Coluna B"], ["1", "2"]] }
      ],
      "childTabs": [
        {
          "tabId": "t.child1",
          "title": "Notas",
          "blocks": [
            { "kind": "paragraph", "text": "Conteúdo da subaba." }
          ],
          "childTabs": []
        }
      ]
    }
  ]
}
```
- **Error Responses** (`application/problem+json`, never containing tokens or document text):
  - `404` `project_not_found` — unknown project.
  - `404` `google_doc_not_linked` — project has no linked Google Doc.
  - `503` `google_not_connected` — Google Docs is not connected.
  - `401` `google_auth_expired` — authorization expired or was revoked (`invalid_grant` / `401`); stale tokens cleared, client config kept for quick reconnect.
  - `403` `google_access_denied` — authorized Google account cannot read this document.
  - `404` `google_doc_not_found` — document does not exist or is inaccessible at Google Docs.
  - `400` `google_unsupported_doc` — file is not a native Google Doc.
  - `429` `google_rate_limited` — Google Docs API rate limit exceeded (fail-fast, no automatic retries).
  - `409` `google_disconnected` — read cancelled because Google was disconnected or client changed while in flight.
  - `502` `google_unreachable` — network failure, timeout, oversized response, or temporary Google 5xx error.

### `DELETE /api/projects/{projectId:guid}/google-doc`
Unlinks the project's Google Doc (`204 No Content`, idempotent). Returns `404 project_not_found` if `projectId` does not exist.
