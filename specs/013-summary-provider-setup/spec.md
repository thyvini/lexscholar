# Feature Specification: In-App Summary Provider Setup

**Feature Branch**: `docs/f013-summary-provider-setup`

**Created**: 2026-12-07

**Status**: Owner-approved feature boundary (`release/0.5.4`)

**Input**: Replace ChatGPT account sign-in completely with an in-app summary service setup that offers ready-made presets (Google Gemini, OpenAI (GPT), Anthropic Claude, Groq, OpenRouter, and local Ollama) plus a flexible custom compatible-service option, keeping historical stored summaries readable and exportable, targeted for `release/0.5.4`.

## Clarifications

### Session 2026-12-07

- Q: How often should LexScholar ask for confirmation before sending document text to an external (cloud) summary provider? → A: Confirm once per saved provider/host and model for ordinary summaries, and always ask fresh after changing provider/model or requesting a regeneration.
- Q: When LexScholar starts on an existing workspace upgraded from v0.5.3, what should happen to leftover ChatGPT sign-in files containing old access and refresh tokens? → A: Automatically delete leftover ChatGPT sign-in token and welcome files on startup, leaving all projects, PDFs, and stored summaries untouched.
- Q: When the researcher clicks Save in the summary provider setup form, should LexScholar save the configuration locally right away without making an external network request, or contact the provider to test the key before saving? → A: Validate format locally and save immediately without contacting the external provider; auth or model errors appear on the first summary request.
- Q: When a provider returns a rate-limit refusal (HTTP 429) while summarizing a multi-chunk PDF, should LexScholar fail immediately with a clear message or wait briefly and retry automatically? → A: Fail immediately on HTTP 429 with a clear Portuguese rate-limit message advising the researcher to try again shortly, with no automatic retries.

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Choose a preset summary provider and generate a summary (Priority: P1)

As a researcher, I want to pick a summary provider from a short list inside LexScholar, paste my API key once (or choose local Ollama with no key), and summarize my PDF documents without editing configuration files or signing in with a ChatGPT account.

**Why this priority**: Replacing ChatGPT sign-in is the core reason for this feature; without a working, non-technical setup path in the interface, the researcher cannot summarize documents at all.

**Independent Test**: On a fresh workspace with a project and an imported PDF, open the provider setup control in the interface (or during onboarding), select a cloud preset (e.g., Google Gemini or Groq), paste a key, keep or adjust the pre-filled model name, save, confirm sending text to the named service, and receive a Brazilian Portuguese summary with validated page citations that survives restart. Repeat with local Ollama (no key required) and confirm no off-machine consent is requested and no traffic leaves this machine.

**Acceptance Scenarios**:

1. **Given** a fresh workspace with no configured summary service, **When** the researcher opens a document's summary view or first-run onboarding, **Then** LexScholar offers in-app summary service setup (never a ChatGPT sign-in button) and does not send any document text until a service is configured.
2. **Given** the setup control is open, **When** the researcher selects any of the six presets (**Google Gemini**, **OpenAI (GPT)**, **Anthropic Claude**, **Groq**, **OpenRouter**, or **Ollama (local)**), **Then** the provider's destination address is filled automatically without requiring the researcher to enter a URL, a default model name is pre-filled and editable, and an API key is required for the five cloud presets and omitted/not required for local Ollama.
3. **Given** the researcher saves a cloud preset with an API key and model name, **When** they return to the setup control or reload the workspace, **Then** the configured provider name, destination host, and model are shown as active, the stored API key itself is never displayed back in the interface, and the configuration persists across restarts.
4. **Given** a cloud provider is configured, **When** the researcher requests their first summary for that saved provider/host and model (or any regeneration), **Then** LexScholar asks for explicit confirmation naming the active provider/host and model (and reminding that document text and any optional instruction will leave this computer), sends nothing on Cancel, remembers ordinary-summary consent for that exact host and model on Confirm, and produces a Brazilian Portuguese summary with validated page citations and recorded provider/model provenance.
5. **Given** local **Ollama** is configured, **When** the researcher requests a summary, **Then** LexScholar processes the document against the local machine only without asking for off-machine transfer consent and without contacting any external network host.
6. **Given** existing summaries stored from earlier versions (such as historical ChatGPT plan summaries), **When** the researcher opens those documents or exports the library after ChatGPT sign-in is removed, **Then** those stored summaries remain readable and exportable with their originally recorded service and model provenance intact.

---

### User Story 2 - Configure a custom compatible service, switch providers, or remove credentials (Priority: P2)

As a researcher (or someone helping set up her workspace), I want to point LexScholar to another compatible summary service when needed, update the model or key without losing saved summaries, or remove the saved configuration cleanly in one step.

**Why this priority**: Presets cover common choices today, while a flexible custom option and clean reconfiguration/removal avoid locking the researcher to one vendor or requiring app updates whenever models or services change.

**Independent Test**: Open the provider setup control, select the custom compatible service option, enter a valid remote HTTPS address (or local loopback address), a model name, and an optional key, save and summarize a document; verify invalid or unencrypted remote addresses are rejected with a clear Portuguese message; then switch to another provider or remove the configuration while a summary is running and confirm the in-progress job stops safely, credentials are deleted from disk, and previously saved summaries remain intact.

**Acceptance Scenarios**:

1. **Given** the researcher chooses **Outro serviço compatível** (custom option), **When** they provide a valid encrypted remote address (`https://`) or local-machine address (`http://localhost` / `http://127.0.0.1` / `http://[::1]`), a model name, and an optional API key, **Then** LexScholar saves the configuration and uses it for subsequent summaries, requiring off-machine confirmation whenever the address is not on this machine.
2. **Given** the researcher enters an invalid address, an unencrypted off-machine address (such as `http://example.com` or a private-network IP), or an empty model name, **When** they attempt to save, **Then** LexScholar refuses the change with a clear Portuguese explanation and leaves any previously saved configuration intact.
3. **Given** a provider is already configured with a saved API key, **When** the researcher updates only the model name (leaving the key field blank), **Then** the existing saved key is retained without forcing them to re-paste it; when switching to a different cloud provider, a new key is required unless one is supplied.
4. **Given** a provider is configured and a summary or regeneration is currently running, **When** the researcher removes the configuration or saves a different provider, **Then** active summary jobs are cancelled cleanly so no further text is sent to the previous provider, any removed credential is deleted from local storage, and already-saved summaries remain intact.

---

### Edge Cases

- **Legacy ChatGPT credentials on upgrade**: If an existing data directory contains leftover ChatGPT sign-in token or welcome files from `v0.5.3` or earlier, LexScholar deletes them automatically during startup (logging only a sanitized warning without blocking startup if removal fails), shows the summary service as unconfigured until the researcher saves a provider, and leaves all projects, PDFs, and stored summaries untouched.
- **Unencrypted remote addresses and redirects**: Unencrypted off-machine addresses are refused at save time; outgoing requests never follow redirects so credentials and document text cannot be redirected to an unintended host.
- **Local service isolation**: When a local address (`localhost`, `127.0.0.1`, `::1`) is configured (either via the Ollama preset or the custom option), name resolution that points off-machine or system proxies must not divert document text away from this computer.
- **Echoed secrets, rate limits, and error hygiene**: If a provider rejects a request (invalid key, quota/rate limit HTTP 429, unknown model, network failure, timeout, oversized or unparseable output), LexScholar fails immediately without automatic retries, reports a clear Portuguese failure message (distinguishing rate-limit refusals so the researcher knows to try again shortly, and including a short sanitized provider reason when safe and no user instruction was sent), never echoes the API key in UI messages or logs, and never logs document text or model output.
- **Corrupted or unreadable local provider settings file**: Treated as unconfigured (never crashing startup); the unreadable file is cleaned up or safely overwritten when the researcher saves a new configuration.
- **Per-summary confirmation on provider/model change**: Changing the configured provider or model requires fresh off-machine confirmation before the next cloud send so text is never sent to a newly selected service under prior consent.
- **Existing summary workflows preserved**: Optional first-summary instruction, non-destructive regeneration with feedback, background progress/polling, explicit stop/cancel, summary deletion confirmation, and library export/deletion continue working identically across providers.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: The system MUST remove all ChatGPT account sign-in, OAuth callback, token refresh, and ChatGPT welcome flows from both the local host and the user interface, automatically delete leftover ChatGPT sign-in token and welcome files during startup (without blocking startup on removal errors), and keep historical stored summaries readable in the interface and included in library exports with their recorded service and model provenance.
- **FR-002**: The system MUST provide an in-app summary service setup control in Portuguese (accessible from the top bar, from the unconfigured summary view, and as an optional step during first-run onboarding) requiring no manual editing of configuration files or environment variables.
- **FR-003**: The setup control MUST offer six ready-made presets — **Google Gemini**, **OpenAI (GPT)**, **Anthropic Claude**, **Groq**, **OpenRouter**, and **Ollama (local)** — each with a fixed trusted service address and a pre-filled editable default model name, plus a seventh **Outro serviço compatível** option accepting a user-supplied base address, model name, and optional API key.
- **FR-004**: The system MUST validate provider configuration locally before saving without making any external network request: require a non-empty model name; require a non-empty API key for cloud presets (unless updating the model of the same already-configured cloud preset); allow no key for local Ollama and optional key for custom services; and for custom addresses accept only valid encrypted remote addresses (`https`) or local-machine loopback addresses (`localhost`, `127.0.0.1`, `::1`), rejecting unencrypted remote or private-network addresses. Authentication or model rejections from the provider are surfaced when a summary is requested.
- **FR-005**: The system MUST store the active provider configuration and API key locally in the workspace data directory with owner-only access, write updates atomically, never return the stored API key to the browser after saving, and never record the API key, document text, prompts, or model output in logs or error responses.
- **FR-006**: The system MUST allow the researcher to view the currently configured provider label, host, and model (and whether a key is stored), update the configuration, or remove the saved configuration in one action; removing or changing the provider MUST cancel any in-progress summary or regeneration jobs while preserving already-saved summaries.
- **FR-007**: Before sending document text to any off-machine provider (any cloud preset or non-loopback custom address), the system MUST obtain explicit confirmation naming the active provider/host and model and stating clearly that the document text and any optional instruction will be sent to that external service (and reminding that free-tier services may retain or train on submitted text per the provider's terms). Once confirmed, ordinary-summary consent MUST be remembered for that exact saved host and model pair; changing the provider, host, or model — or requesting a regeneration — MUST require fresh confirmation. Local loopback services MUST NOT prompt for off-machine transfer confirmation and MUST enforce loopback-only connections without proxies.
- **FR-008**: Summaries generated through any configured preset or custom service MUST preserve existing summary guarantees: Brazilian Portuguese output, validated citations restricted to readable pages, omission reporting for invalid citations, optional user instruction support, background execution with progress updates, non-destructive regeneration, explicit deletion confirmation, and recorded host/model provenance.
- **FR-009**: Outgoing provider calls MUST refuse HTTP redirects, bound response size and request duration, fail immediately without automatic retries on rate-limit refusals (HTTP 429), and surface clear Portuguese failure messages (distinguishing unconfigured service, unreachable/timeout, rate-limited, refused requests, and unusable output) while redacting the API key if echoed by a provider error.
- **FR-010**: All state-changing provider setup endpoints MUST enforce the existing local-host security boundaries (loopback-only binding, Host/Origin validation, and antiforgery protection).

### Key Entities *(include if feature involves data)*

- **Provider Preset**: A curated summary service definition with a stable identifier, Portuguese display label, fixed base address, whether it runs locally or off-machine, whether an API key is required, and a default model name.
- **Summary Service Configuration**: The single active locally persisted configuration for the workspace: chosen preset or custom mode, validated base address, model name, optional secret API key (write-only from the browser's perspective), and whether off-machine confirmation has been given for the current host and model.
- **Stored Summary (existing)**: Unchanged persisted summary entity retaining its originally recorded service host and model provenance alongside validated points and page lists.

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: On a clean workspace, the researcher can pick any of the six presets, paste a key (or select Ollama with no key), save, and start a document summary in under 1 minute without touching any file or environment variable.
- **SC-002**: Zero references to ChatGPT OAuth sign-in remain reachable in the user interface or host routes, while 100% of existing historical stored summaries (including previously generated ChatGPT plan summaries) remain visible in the interface and present in exported library archives.
- **SC-003**: 100% of cloud summary requests require explicit confirmation naming the active provider/host and model before any document text leaves the machine, and 0% of cancelled, unconfigured, or invalid-configuration attempts transmit document text.
- **SC-004**: 100% of local-service requests stay strictly on loopback without proxies and complete without off-machine consent prompts, and 100% of unencrypted off-machine custom addresses are rejected before saving.
- **SC-005**: Stored API keys never appear in any HTTP response, browser storage, UI output, or host log, and removing the provider immediately deletes the stored credential and stops any running summary jobs without losing saved summaries.
- **SC-006**: All automated verification passes with zero skips across both supported native platforms (Linux x86-64 and macOS ARM64) and both supported browsers (Chromium and Firefox).

## Assumptions

- **Single active provider at a time**: LexScholar stores one active summary service configuration per workspace (no multi-profile switcher or per-project provider overrides) to stay within Constitution Principle V (simplicity) and the 10–15 task feature budget.
- **Protocol compatibility**: All six presets (Google Gemini, OpenAI, Anthropic Claude, Groq, OpenRouter, Ollama) and the custom option share the standard chat-completions request/response protocol already verified in LexScholar's earlier history.
- **Default models are editable**: Preset default model names reflect current lightweight/fast models at implementation time and can be edited directly in the UI so LexScholar never needs a code release just to adopt a newer model.
- **No billing or quota management inside LexScholar**: The researcher manages API keys, spending limits, or free-tier settings directly with their chosen provider; LexScholar surfaces provider rate-limit or auth refusals cleanly in Portuguese.
- **No breaking data migrations**: Stored summaries keep their existing storage structure and recorded host/model provenance unchanged.
