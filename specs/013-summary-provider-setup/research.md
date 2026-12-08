# Research & Technical Decisions: F013 — In-App Summary Provider Setup

**Feature**: `specs/013-summary-provider-setup/spec.md` · **Date**: 2026-12-07

Each technology and architecture choice below records the decision, rationale, and rejected alternatives per LexScholar Constitution Principle VI.

## 1. Wire protocol: Recover F003 `ChatCompletions.fs` + `ServiceLocation` from git `2891fe0`

- **Decision**: Recover `src/LexScholar.Infrastructure/ChatCompletions.fs`, `ServiceLocation` (`Summaries.fs`), `ChatCompletionsTests.fs`, and `FakeChatService.fs` from commit `2891fe0` (pre-PR #225), and add a dedicated `Summarize.ServiceError.RateLimited of message: string option` case for HTTP `429`.
- **Rationale**: All six requested presets — Google Gemini (`https://generativelanguage.googleapis.com/v1beta/openai`), OpenAI (`https://api.openai.com/v1`), Anthropic Claude (`https://api.anthropic.com/v1`), Groq (`https://api.groq.com/openai/v1`), OpenRouter (`https://openrouter.ai/api/v1`), and Ollama (`http://127.0.0.1:11434/v1`) — plus virtually all self-hosted or third-party inference gateways support the standard OpenAI-compatible `POST {endpoint}/chat/completions` request/response format. The recovered F003 adapter already implements every required security and reliability boundary: `AllowAutoRedirect = false`, `connectLoopbackOnly` + `UseProxy = false` for local hosts, 1 MB response cap, header+body timeout enforcement, sanitized 300-char `error.message` extraction with API-key redaction (`[key]`), and zero-content logging.
- **Alternatives considered**:
  - *Separate provider-native SDKs/clients (Google Generative AI REST, Anthropic `/v1/messages`, Ollama `/api/chat`, OpenAI Responses)*: Multiplies adapter, test, and error-mapping code by 4–6× with no user-visible benefit for LexScholar's single-turn JSON summary prompts (violates Constitution V).
  - *Consumer-plan OAuth ("Sign in with Google/Claude")*: Researched before specification; neither Google (Gemini AI Pro/Ultra) nor Anthropic (Claude Pro/Max) permits consumer subscription OAuth in local third-party apps.
  - *OpenRouter OAuth PKCE only*: Locks the researcher into one intermediary and prevents direct use of Gemini, Groq, Claude, OpenAI, or offline Ollama.

## 2. Curated presets + editable default models + custom compatible option

- **Decision**: Define six immutable presets in `LexScholar.Domain.SummaryProvider` alongside a `Custom` option (`Outro serviço compatível`):
  - `gemini` — **Google Gemini** (`https://generativelanguage.googleapis.com/v1beta/openai`, cloud, key required, default `gemini-3.5-flash-lite`)
  - `openai` — **OpenAI (GPT)** (`https://api.openai.com/v1`, cloud, key required, default `gpt-5-mini`)
  - `claude` — **Anthropic Claude** (`https://api.anthropic.com/v1`, cloud, key required, default `claude-haiku-4-5`)
  - `groq` — **Groq** (`https://api.groq.com/openai/v1`, cloud, key required, default `qwen/qwen3.8-27b`)
  - `openrouter` — **OpenRouter** (`https://openrouter.ai/api/v1`, cloud, key required, default `openrouter/free`)
  - `ollama` — **Ollama (local)** (`http://127.0.0.1:11434/v1`, local, no key, default `qwen2.5:7b`)
  - `custom` — **Outro serviço compatível** (user-entered base URL: `https://` remote or loopback `http://`, optional key, user-entered model)
- **Rationale**: Non-technical setup is reduced to picking a provider and pasting a key (or picking Ollama with no key), while keeping the model text box editable ensures LexScholar never requires a code release when providers deprecate or rename models. Restricting `custom` endpoints to `https://` for remote hosts or `http://` on loopback (`ServiceLocation.classify = Local`) prevents accidental plaintext transmission of API keys or PDF text over a LAN or the internet, and rejects embedded URL credentials (`user:pass@host`), query strings, and fragments.
- **Alternatives considered**:
  - *Dynamic `/models` fetch on selection*: Requires a live network call with credentials before saving (rejected in clarification Q3: save validates locally without external network traffic) and fails offline or before Ollama starts.
  - *Raw `appsettings.json` + environment variables (original F003)*: Too complex for a non-technical researcher (documented in `docs/notes/summary-service-access.md`).

## 3. Credential storage, secret hygiene, and upgrade cleanup

- **Decision**: Store the single active configuration in `<DataDirectory>/summary-provider.json` via `SummaryProviderStore.fs`, reusing `ChatGptCredentials.fs`'s atomic write pattern: create a random temp file with `UnixFileMode.UserRead ||| UnixFileMode.UserWrite` (`0600`), flush to disk, and `File.Move(..., overwrite = true)`. Never return `apiKey` in `GET`/`PUT /api/summary/provider` responses (return `hasApiKey: bool` only). Delete legacy `chatgpt-signin.json`, `chatgpt-signin.json.*.tmp`, and `chatgpt-welcome-shown` during `StorageCleanup.run` at startup (best-effort; report `LegacyCredentialCleanupIncomplete` for a sanitized warning without blocking startup).
- **Rationale**: Owner-only `0600` file storage inside the already-locked workspace data directory works identically on Linux x86-64 and macOS ARM64 with zero external keychain/daemon dependencies or OS permission popups, keeps all workspace state in one directory, and prevents stale ChatGPT OAuth tokens from lingering after upgrade (clarification Q2).
- **Alternatives considered**:
  - *OS Keychain / libsecret*: Introduces platform-specific native interop and headless/CI friction on Linux (`gnome-keyring` absent in CI) without clear benefit over `0600` inside the researcher's single-user data directory.
  - *Storing in SQLite `workspace.sqlite`*: Mixing secret credentials into the database risks leaking them in future DB copies or diagnostics; a separate `0600` file keeps secrets isolated and trivially removable.

## 4. Concurrency, consent binding, and job cancellation on provider change

- **Decision**: Replace `ChatGptAccess.Vault` with `SummaryProviderAccess.Vault` using the same single-lock (`SemaphoreSlim` / monitor) and `SendRun` linked cancellation-token pattern:
  - Ordinary-summary consent (`Confirmed: bool`) is persisted in `summary-provider.json` and cleared automatically whenever the saved `(Endpoint, Model)` changes.
  - Cloud regeneration (`POST .../summary/regenerate`) always requires `confirmSend: true` even when `Confirmed` is true (preserving F006 T024/T025).
  - Local loopback services (`ServiceLocation.classify endpoint.Host = Local`) skip off-machine confirmation completely.
  - Saving a changed provider configuration (`PUT /api/summary/provider`) or removing it (`DELETE /api/summary/provider`) cancels all active `SendRun` tokens under the vault lock so running summaries/regenerations stop promptly without overwriting saved summaries.
- **Rationale**: Reusing the proven `Vault` + `SendRun` pattern guarantees race-free confirmation persistence and immediate cancellation when credentials are removed or changed (FR-006, FR-007), while eliminating ~500 lines of OAuth/PKCE/JWKS/token-refresh state.
- **Alternatives considered**:
  - *Unfenced file reads without a vault lock*: Risks concurrent save/remove and confirmation updates clobbering each other or leaving in-flight summaries sending chunks to a removed provider.

## 5. Fail-fast HTTP 429 rate-limit handling

- **Decision**: Map HTTP `429` in `ChatCompletions.fs` to `Summarize.ServiceError.RateLimited (sanitizedMessage)` with zero automatic retries, surfaced by `SummaryEndpoints.fs` as job failure code `"rate_limited"` and rendered in Portuguese by `FailureTexts.fs`.
- **Rationale**: Confirmed in clarification Q4; keeps the completion client deterministic, simple, and immediately responsive to Stop/Cancel, with clear user guidance to wait a moment and retry.
- **Alternatives considered**:
  - *Automatic `Retry-After` backoff loop*: Adds hidden multi-minute delays and timer/backoff complexity before real-world rate limits have been observed.
