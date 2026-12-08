# Data Model: F013 — In-App Summary Provider Setup

**Feature**: `specs/013-summary-provider-setup/spec.md` · **Date**: 2026-12-07

## 1. Domain Types (`src/LexScholar.Domain/`)

### `ServiceLocation` (restored in `Summaries.fs`)
- `Local`: host is `localhost` (case-insensitive) or a loopback IP literal (`127.0.0.0/8`, `::1`, bracketed IPv6 accepted).
- `Elsewhere`: every other host (including RFC 1918 private IPs, `0.0.0.0`, and public domains).

### `ProviderId` (`SummaryProvider.fs`)
```text
Gemini | OpenAi | Claude | Groq | OpenRouter | Ollama | Custom
```
Wire strings: `"gemini"`, `"openai"`, `"claude"`, `"groq"`, `"openrouter"`, `"ollama"`, `"custom"`.

### `ProviderPreset` (`SummaryProvider.fs`)
| Field | Type | Constraints |
|---|---|---|
| `Id` | `ProviderId` | One of the 6 curated presets |
| `Code` | `string` | Wire identifier (`"gemini"`, `"openai"`, `"claude"`, `"groq"`, `"openrouter"`, `"ollama"`) |
| `Label` | `string` | Display label (`"Google Gemini"`, `"OpenAI (GPT)"`, `"Anthropic Claude"`, `"Groq"`, `"OpenRouter"`, `"Ollama (local)"`) |
| `Endpoint` | `Uri` | Fixed trusted base URL (no trailing slash) |
| `DefaultModel` | `string` | Editable pre-filled default model name |
| `RequiresApiKey` | `bool` | `true` for the 5 cloud presets, `false` for `Ollama` |
| `IsLocal` | `bool` | `false` for the 5 cloud presets, `true` for `Ollama` |

### `SummaryProviderConfig` (`SummaryProvider.fs`) — persisted locally
| Field | Type | Validation / Rules |
|---|---|---|
| `Provider` | `ProviderId` | Preset or `Custom` |
| `Endpoint` | `Uri` | Fixed preset URI, or validated custom URI: scheme `https` (anywhere) or `http` (only when `ServiceLocation.classify Host = Local`); no userinfo (`user:pass@`), no query, no fragment |
| `Model` | `string` | Trimmed, non-empty, `<= 200` chars, no control characters |
| `ApiKey` | `string option` | Secret; trimmed non-empty when present, `<= 4096` chars, no control/newline characters; required for the 5 cloud presets; `None` for `Ollama`; optional for `Custom` |
| `Confirmed` | `bool` | Always `false` initially on a new `(Endpoint, Model)` pair; set to `true` when the researcher confirms an off-machine send for this exact `(Endpoint, Model)`. Ignored (`false`) for `Local` services. |

### `ProviderValidationError` (`SummaryProvider.fs`)
- `UnknownProvider`
- `MissingModel` / `InvalidModel`
- `MissingApiKey` / `InvalidApiKey`
- `MissingEndpoint` / `InvalidEndpoint` / `InsecureRemoteEndpoint`

### `SummaryProviderStatus` (public, safe view — NEVER contains `ApiKey`)
| Field | Type | Description |
|---|---|---|
| `Provider` | `string` | Wire code (`"gemini"`..`"custom"`) |
| `Label` | `string` | Display label (preset label or `"Outro serviço compatível"`) |
| `Endpoint` | `string` | Normalized base URL |
| `Host` | `string` | `Endpoint.Host` (shown in UI & consent dialog) |
| `Model` | `string` | Active model name |
| `IsLocal` | `bool` | `ServiceLocation.classify Host = Local` |
| `HasApiKey` | `bool` | `config.ApiKey.IsSome` (boolean only) |
| `Confirmed` | `bool` | Whether ordinary-summary off-machine consent is recorded for this `(Endpoint, Model)` |

## 2. Local Persistence (`<DataDirectory>/summary-provider.json`)

- **Permissions**: Created as `<DataDirectory>/summary-provider.json.<random>.tmp` with `0600` (`UserRead ||| UserWrite`), flushed, then atomically renamed over `summary-provider.json`.
- **Format (`version: 1`)**:
  ```json
  {
    "version": 1,
    "provider": "gemini",
    "endpoint": "https://generativelanguage.googleapis.com/v1beta/openai",
    "model": "gemini-3.5-flash-lite",
    "apiKey": "secret-value-or-omitted",
    "confirmed": false
  }
  ```
- **Malformed/unreadable handling**: If `summary-provider.json` fails JSON parsing or domain validation, `SummaryProviderStore.read` deletes it (plus any `summary-provider.json.*.tmp` leftovers) and returns `None` (unconfigured).
- **Legacy upgrade cleanup (`StorageCleanup.run`)**: Startup deletes `chatgpt-signin.json`, `chatgpt-signin.json.*.tmp`, and `chatgpt-welcome-shown` if present. Failure sets `CleanupReport.LegacyCredentialCleanupIncomplete = true` so `Program.fs` logs a sanitized warning without blocking startup.

## 3. State Transitions

1. **Unconfigured → Configured (`PUT /api/summary/provider`)**:
   - Validates input against `existing = None` (cloud preset requires `apiKey`).
   - Saves atomically with `Confirmed = false`.
2. **Configured → Updated (`PUT /api/summary/provider`)**:
   - **Same cloud preset (or same custom host) with blank `apiKey`**: preserves `existing.ApiKey`.
   - **Different preset or different custom host with blank `apiKey`**: requires a new `apiKey` for cloud presets; clears `ApiKey` for Ollama or custom (unless supplied).
   - **Preserving `Confirmed`**: kept `true` only if `new.Endpoint = existing.Endpoint && new.Model = existing.Model && new.Provider = existing.Provider`; otherwise reset to `false`.
   - **Active jobs**: if the effective config changed (provider, endpoint, model, or key), cancels all active `SendRun` tokens under the vault lock.
3. **Configured → Confirmed (`POST .../summary` with `confirmSend: true`)**:
   - For `Elsewhere` providers when `not config.Confirmed`: sets `Confirmed = true` and saves atomically under the vault lock before releasing the send.
   - For `POST .../summary/regenerate`: always requires `confirmSend: true` for `Elsewhere` providers regardless of `config.Confirmed`.
4. **Configured → Unconfigured (`DELETE /api/summary/provider`)**:
   - Cancels all active `SendRun` tokens under the vault lock and deletes `summary-provider.json` (+ temp files). Stored SQLite summaries in `DocumentSummaries` are untouched.

## 4. Database Schema

No SQLite schema changes or migrations. Existing `DocumentSummaries` rows (including historical rows with `ServiceHost = "ChatGPT plan"`) remain readable, displayable, and exportable unchanged.
