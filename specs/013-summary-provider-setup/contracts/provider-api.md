# HTTP Contract: F013 — Summary Provider Setup & Summary Execution

**Feature**: `specs/013-summary-provider-setup/spec.md` · **Date**: 2026-12-07

All routes remain loopback-only (`127.0.0.1`). Every unsafe request (`PUT`, `POST`, `DELETE`) requires `Host`/`Origin` validation and the `X-CSRF-TOKEN` header from `GET /api/antiforgery`.

## Removed Routes (FR-001)

The following F005 routes are removed completely (return 404):
- `GET /api/summary/destinations`
- `POST /api/chatgpt/sign-in`
- `GET /auth/callback`
- `POST /api/chatgpt/sign-out`
- `POST /api/chatgpt/welcome/dismiss`

## Provider Setup Routes

### `GET /api/summary/provider`

Returns the list of curated presets and the active configuration (without any secret key).

**Response `200 OK`**:
```json
{
  "presets": [
    {
      "provider": "gemini",
      "label": "Google Gemini",
      "endpoint": "https://generativelanguage.googleapis.com/v1beta/openai",
      "defaultModel": "gemini-3.5-flash-lite",
      "requiresApiKey": true,
      "isLocal": false
    }
  ],
  "active": {
    "provider": "gemini",
    "label": "Google Gemini",
    "endpoint": "https://generativelanguage.googleapis.com/v1beta/openai",
    "host": "generativelanguage.googleapis.com",
    "model": "gemini-3.5-flash-lite",
    "isLocal": false,
    "hasApiKey": true,
    "confirmed": false
  }
}
```
When unconfigured, `"active": null`. **`apiKey` is never present in any response.**

### `PUT /api/summary/provider`

Validates locally (no external network call) and atomically saves the active summary provider configuration. Cancels any running summary jobs if the configuration changed.

**Request body** (capped at 16 KiB):
```json
{
  "provider": "gemini",
  "endpoint": null,
  "model": "gemini-3.5-flash-lite",
  "apiKey": "optional-or-required-secret"
}
```
- For presets (`gemini`, `openai`, `claude`, `groq`, `openrouter`, `ollama`): `endpoint` is ignored and fixed to the preset URL.
- For `custom`: `endpoint` is required (`https://...` or loopback `http://...`).
- When updating the same cloud preset (or same custom host), omitting `apiKey` or sending `""`/`null` preserves the previously saved key. For `custom`, sending `"clearApiKey": true` explicitly removes a saved optional key.

**Responses**:
- `200 OK`: Same shape as `GET /api/summary/provider` (never includes `apiKey`).
- `400 Bad Request` (ProblemDetails with `code`):
  - `invalid_provider_config` — includes a `reason` extension (`unknown_provider`, `missing_model`, `invalid_model`, `missing_api_key`, `invalid_api_key`, `missing_endpoint`, `invalid_endpoint`, `insecure_remote_endpoint`) and safe human-readable detail (never echoing the submitted key).

### `DELETE /api/summary/provider`

Cancels any running summary or regeneration jobs and deletes `summary-provider.json` from disk. Idempotent. Stored SQLite summaries are untouched.

**Response**: `204 No Content`.

## Summary Endpoint Changes (`SummaryEndpoints.fs`)

Routes unchanged:
- `POST /api/projects/{projectId}/documents/{documentId}/summary`
- `POST /api/projects/{projectId}/documents/{documentId}/summary/regenerate`
- `POST /api/projects/{projectId}/documents/{documentId}/summary/cancel`
- `GET /api/projects/{projectId}/documents/{documentId}/summary`
- `GET /api/projects/{projectId}/documents/{documentId}/summary/regenerate`
- `GET /api/projects/{projectId}/documents/{documentId}/summary/saved`
- `DELETE /api/projects/{projectId}/documents/{documentId}/summary`
- `GET /api/summaries`

### Updated Status / Problem Codes on `POST .../summary` and `POST .../summary/regenerate`

1. **Unconfigured (`503 Service Unavailable`)**:
   ```json
   {
     "status": 503,
     "title": "Summary service not configured",
     "detail": "Configure a summary provider before summarizing documents. Nothing was sent.",
     "code": "summary_not_configured"
   }
   ```
2. **Off-machine confirmation required (`409 Conflict`)**:
   Returned for cloud presets and non-loopback custom addresses when ordinary consent is not yet recorded for the current `(endpoint, model)`, OR on every `POST .../summary/regenerate` when `confirmSend` is not `true`. Never returned for local loopback services.
   ```json
   {
     "status": 409,
     "title": "Confirmation needed",
     "detail": "Document text and any optional instruction will be sent to Google Gemini (generativelanguage.googleapis.com) using model gemini-3.5-flash-lite. Nothing was sent.",
     "code": "confirmation_required",
     "providerLabel": "Google Gemini",
     "serviceHost": "generativelanguage.googleapis.com",
     "model": "gemini-3.5-flash-lite"
   }
   ```
3. **Job failure codes (`GET .../summary` when `status == "failed"`)**:
   - `not_enough_text` — no valid cited points
   - `rate_limited` — provider returned HTTP `429` (fail-fast, no retries)
   - `provider_changed` — running job cancelled because the researcher changed or removed the provider configuration
   - `service_failed` — unreachable, timeout, redirect, auth/model/status refusal, or unusable output (sanitized provider message included only when no user instruction was sent; API key always redacted as `[key]`)
4. **Stored summary provenance (`status == "finished"`)**:
   - Newly generated summaries record `serviceHost = config.Endpoint.Host` and `model = config.Model`.
   - Historical summaries (e.g., `serviceHost = "ChatGPT plan"`) continue to be returned and exported unchanged.
