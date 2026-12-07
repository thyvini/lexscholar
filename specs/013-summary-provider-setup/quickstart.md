# Quickstart Validation Guide: F013 — In-App Summary Provider Setup

**Feature**: [spec.md](spec.md) · **Contract**: [provider-api.md](contracts/provider-api.md) · **Data Model**: [data-model.md](data-model.md)

## Prerequisites

- .NET SDK pinned in `global.json`
- Playwright browsers installed (`scripts/install-browsers.sh`) for browser journeys
- Local host started via `dotnet run --project src/LexScholar.Server` (or an isolated temporary workspace in tests)

## Automated Verification

```sh
scripts/check.sh T001 T002 ...   # targeted slices during development
dotnet build LexScholar.sln -c Release --no-restore -warnaserror
dotnet test --solution LexScholar.sln --configuration Release
```

## End-to-End Researcher Validation Scenarios

### 1. Preset cloud setup, consent, summary, and restart (SC-001, SC-003, SC-005)
1. Start LexScholar on a clean data directory and open `http://127.0.0.1:5000`.
2. Confirm no ChatGPT sign-in button exists during onboarding or in the top bar.
3. Open **Serviço de resumo** (during onboarding or from the top bar), select **Google Gemini** (or **Groq** / **OpenRouter** / **OpenAI (GPT)** / **Anthropic Claude**), verify the endpoint field is not required and a default model is pre-filled, paste an API key, and click **Salvar**.
4. Reload the page and confirm the active provider label, host, and model are shown, while the API key is never displayed back (nor present in `GET /api/summary/provider` or browser storage).
5. Create a project, import a PDF, open it, and click **Resumir**.
6. Verify the confirmation dialog names the active provider/host and model and includes the external transfer / free-tier notice. Click **Cancelar** and verify nothing is sent.
7. Click **Resumir** again and confirm. Verify a Brazilian Portuguese summary with validated page citations and recorded `serviceHost` / `model` appears and survives a host restart.
8. Request a summary for a second PDF under the same saved `(host, model)` and confirm no duplicate ordinary-send modal appears; request a regeneration and confirm fresh confirmation IS requested.

### 2. Local Ollama setup with zero off-machine prompts (SC-004)
1. Open **Serviço de resumo**, pick **Ollama (local)**, verify no API key is required, save, and summarize a PDF against a running local Ollama instance.
2. Verify no off-machine confirmation dialog is shown and no external host is contacted.

### 3. Custom compatible service, validation, switching, and credential removal (SC-004, SC-005)
1. Pick **Outro serviço compatível**, try saving `http://example.com/v1` (or `http://192.168.1.5:8000/v1`), and verify save is rejected with a Portuguese explanation while the previous configuration remains intact.
2. Save a valid `https://...` or `http://127.0.0.1:<port>/v1` address and model.
3. Update only the model name on a cloud preset without re-entering the key, save, and confirm the saved key is preserved while ordinary consent resets for the new model.
4. Click **Remover configuração** while a summary is in progress and verify the running job cancels, `summary-provider.json` is deleted from the data directory, and already-saved summaries remain readable.

### 4. Upgrade from v0.5.3 and historical summary preservation (SC-002)
1. Seed a workspace containing leftover `chatgpt-signin.json`, `chatgpt-welcome-shown`, and a stored SQLite summary with `serviceHost = "ChatGPT plan"`.
2. Start LexScholar: verify the leftover ChatGPT files are deleted at startup, `/api/chatgpt/sign-in` and `/auth/callback` return `404`, the historical summary opens with its `"ChatGPT plan"` provenance intact, and **Exportar biblioteca** includes the historical summary in the ZIP archive.
