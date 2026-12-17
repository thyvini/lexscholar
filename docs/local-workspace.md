# Your local LexScholar workspace

This page explains where LexScholar keeps your research projects and PDFs, how it handles them, and which controls are not available yet.

## Where your data is stored

LexScholar keeps its workspace in one folder on your computer, the **data directory**. Summarizing can also send document text and instructions to an external service, as explained below.

- By default: `$XDG_DATA_HOME/lexscholar`, or `~/.local/share/lexscholar` if `XDG_DATA_HOME` is not set (or is not an absolute path).
- To use another folder, set `LexScholar:DataDirectory` when starting LexScholar, either as an environment variable or as a command-line option:

  ```sh
  LexScholar__DataDirectory=/home/me/research/lexscholar dotnet LexScholar.Server.dll
  dotnet LexScholar.Server.dll --LexScholar:DataDirectory=/home/me/research/lexscholar
  ```

  The path must be absolute. It cannot be the filesystem root or an existing file. LexScholar refuses to start and says why if the path is not usable.

  Run these commands from the folder LexScholar was published to, or add `--contentRoot <that folder>`. Started anywhere else, LexScholar still runs, but the browser app does not load: its files are not found.

To see which folder a running LexScholar uses, look at its console output when it starts. One of the first messages names it:

```text
info: LexScholar.Server[0]
      Using data directory /home/me/.local/share/lexscholar.
```

The path is only written to this local log; it is never sent to the browser.

LexScholar creates the folder if it does not exist, readable only by your user account (mode `0700`). Inside it you will find:

| Item | What it holds |
|---|---|
| `workspace.sqlite` | Your projects, active project, library records (original filename, size, page count, import time), project associations and roles, saved summaries and their generation details, linked Google Doc metadata (`ProjectGoogleDocs`: document ID and link timestamp only — zero manuscript text), project notes (**Caderno**, in `ProjectNotes`: title, plain-text/Markdown-friendly body, page citations, and creation/update timestamps — see below), saved grounded Q&A entries (**Perguntas**, in `QaEntries`: question, scope, grounded points, verified citations, index-coverage snapshot, AI provenance, and creation timestamp — see below), the local per-page search index described below (`DocumentIndexStates`, `DocumentPages`, and the `DocumentPagesFts` full-text index), and deletion journals and results. |
| `originals/` | The PDFs you imported, exactly as imported. Each file is read-only and has a generated name; your original filename is never used as a file name. |
| `staging/` | Uploads in progress. Anything left here is deleted the next time LexScholar starts. |
| `quarantine/` | Stored PDFs that ended up without a library record because an import was interrupted (for example by a crash). LexScholar moves them here when it starts and logs a warning; it never deletes them. You can inspect or delete them yourself. |
| `exports/` | Temporary export archives. LexScholar cleans up abandoned archives on startup; cleanup can fail, leaving files for a later attempt. |
| `summary-provider.json` | When a summary provider is configured, your selected provider, base URL, model, optional API key, and cloud send-confirmation record. Created with owner-only permissions (`0600`); treat it as a secret. Legacy ChatGPT sign-in files (`chatgpt-signin.json`, `chatgpt-signin.json.*.tmp`, `chatgpt-welcome-shown`) are deleted automatically at startup. |
| `google-docs-auth.json` | When Google Docs is configured, your self-configured Google Cloud Desktop OAuth Client ID, Client Secret, and optional read-only OAuth tokens (`version: 1`). Created with owner-only permissions (`0600`); treat it as a secret. Never included in library exports. |
| `.lexscholar.lock` | Marks the folder as in use. Only one running LexScholar can use a data directory at a time; a second one refuses to start. Several browser tabs can use the same running LexScholar. |

## How your data is handled

- **Local workspace, optional external processing.** Projects, imported PDFs and saved summaries are stored locally. When you request an external summary, document text and any optional instruction leave your computer; see below.
- **Only your computer can connect.** LexScholar listens only on `127.0.0.1` (port 5000 by default; change it with `LexScholar:Port`) and rejects requests from other websites.
- **Originals are kept unchanged.** An imported PDF is stored byte for byte, made read-only and never overwritten.
- **One copy of identical files.** If you import a PDF whose bytes are identical to one already in the library, LexScholar reuses the existing record instead of storing a second copy, even under a different filename. A SHA-256 checksum is used only to find possible duplicates; files are then compared byte for byte.
- **Your filename is for display only.** The original filename is shown in the library but never used to locate the file.
- **Removing a document from a project keeps it in the library.** The PDF and its other project associations stay, but the removed association's saved summary is deleted.
- **Unavailable documents keep their records.** When you open a document, LexScholar checks that its stored file exists, can be read and has the recorded size. If not, you get a clear "document unavailable" error, and the library record and project associations are left as they are. LexScholar does not re-check file contents when opening, so a change made outside LexScholar that keeps the same file size is not detected.

## Summaries, provider setup and consent

To generate new summaries, configure a summary service inside the app through **Serviço de resumo** (in the top bar or step 3 of first-run onboarding). LexScholar provides six ready-to-use presets plus a custom compatible option:

- **Cloud presets (API key required):** **Google Gemini**, **OpenAI (GPT)**, **Anthropic Claude**, **Groq**, and **OpenRouter**, each with a trusted endpoint and an editable default model.
- **Local preset (no API key):** **Ollama (local)** at `http://127.0.0.1:11434/v1` with an editable default model.
- **Outro serviço compatível:** any OpenAI-compatible remote `https://` endpoint or local loopback `http://` endpoint (`localhost`, `127.0.0.0/8`, `::1`), with an editable model and optional API key. Unencrypted remote `http://` addresses are rejected.

Saving a provider validates the configuration locally without making external network requests and stores it in `summary-provider.json` (`0600`). API keys are never returned in HTTP responses, displayed back in the interface, stored in browser storage, or included in library exports. Updating only the model on the same cloud preset or custom host keeps the saved key; changing to a different provider or custom host requires a new key (when applicable) and clears any previous host's key.

Before the first ordinary summary sent to a cloud or remote custom `(service, model)` pair, LexScholar asks you to confirm sending the document's extracted text and any optional instruction to the named provider, host, and model, and reminds you that free tiers may enforce tighter rate limits or different data-retention policies. Cancel if you do not want to send them. After confirmation, later ordinary summaries for that same saved `(service, model)` pair can run without re-prompting; changing the provider, host, or model resets confirmation, and regenerating an existing summary with feedback asks for confirmation every time. **Ollama (local)** and custom loopback `http://` services connect only to loopback with proxies disabled and summarize without off-machine confirmation prompts.

Rate limits (`HTTP 429`) fail immediately with a Portuguese rate-limit notice and no automatic retries. An optional initial instruction or regeneration feedback is sent along with document text, including in multi-part summary requests. LexScholar does not separately save the instruction or feedback, but the generated summary may reflect it and is saved locally. Summaries are generated for your review and are not verified. Stopping a request cannot recall data already sent, and how an external service uses or retains sent data is governed by that provider's terms and account settings.

To remove your saved configuration and key, open **Serviço de resumo** and choose **Remover configuração**. LexScholar cancels any running summary, deletes `summary-provider.json`, and keeps all previously saved summaries (including historical `"ChatGPT plan"` summaries) readable and exportable.

The browser uses session storage for onboarding state and, when applicable, a pending library-deletion confirmation used for retry and reconciliation. These are separate from the workspace folder and never hold API keys, Google OAuth secrets, Google tokens, or Google Doc text.

## Searching PDFs locally and summarizing large PDFs

PDF text is searched **entirely on your computer**; indexing and searching make zero external network calls and host logs never record your queries, PDF text, or search excerpts.

- **Local per-page index (SQLite FTS5).** When a PDF is imported, LexScholar automatically extracts its readable text page by page and stores it in a local SQLite FTS5 index inside `workspace.sqlite` (`DocumentPages` plus the external-content `DocumentPagesFts` virtual table, tokenized with `unicode61 remove_diacritics 2`, so searches are case- and diacritic-insensitive: `constituicao` finds `Constituição`). PDFs imported before this capability existed are backfilled in the background at startup without blocking the workspace; you can also re-index pending or failed documents manually from the search view. Deleting a document from the library removes its index rows at the same time.
- **The index is derived and rebuildable — and excluded from exports.** The FTS5 index is a local convenience copy of text already in your original PDFs, so it can always be rebuilt by re-indexing. It is intentionally **not** included in F002 ZIP library exports, which remain portable archives of the original PDFs (`pdf/<id>.pdf`), `manifest.json`, saved summaries, and project notes (see below) — no duplicated index dumps or page-text copies.
- **Image-only pages are disclosed, never OCR'd.** Pages with no readable text layer (scanned/image-only or blank pages) cannot be searched or summarized, because LexScholar performs **no OCR**. The search view explicitly discloses, in Brazilian Portuguese, how many unreadable pages and documents are in the searched scope — including when a search returns zero hits — and per-document indexing status lists the unreadable page numbers.
- **Search syntax: prefix and phrase, but no stemming.** A trailing `*` is a lexical prefix search (for example `trabalhador*` finds `trabalhador` and `trabalhadores`), and `"..."` is an exact phrase search (for example `"danos morais"`). There is **no Portuguese morphological stemmer** in F008, so different inflections do not match automatically unless you use a prefix. Punctuation-heavy legal citations such as `art. 5º` or `14.133/2021`, unmatched quotes, and words such as `not`/`or`/`near` are handled safely — every clause is quoted before it reaches FTS5, so they never cause syntax errors. Results are ranked excerpts with matched terms highlighted as plain text and a clickable link opening the PDF at that exact physical page (`/api/documents/{id}/content#page={N}`, new tab) in scopes **Projeto atual**, **Este documento**, or **Biblioteca compartilhada** (whole shared library).
- **Summarizing PDFs over 100 pages (subset summarization).** Whole-document summaries remain capped at 100 pages. For a PDF with more than 100 pages, search inside the document (or type bounded range expressions such as `1-25, 42, 105-120`) and select up to **100 physical pages**; duplicates are removed and pages are sorted before the cap is enforced. Empty selections, selections over 100 pages, out-of-range pages, and selections with no readable text are rejected locally in Portuguese and nothing is sent to any provider. When the summary provider is off-machine (cloud), the confirmation dialog discloses the provider, host, model, and the **exact number of selected readable pages** about to leave your machine; a local loopback provider (Ollama) skips that confirmation as before. Only the selected pages' text is sent. The resulting summary cites only physical pages that were actually sent (e.g. `#page=105`), shows a partial-coverage banner such as `Resumo parcial: 3 de 120 páginas`, and lists any unreadable selected pages. Regenerating a large-PDF summary defaults to the currently selected (or previously covered) pages and is **non-destructive**: your saved summary stays intact until the new one validates, and cancellation keeps it.

## Read-only Google Docs

Each research project can link **at most one** private Google Doc manuscript (**Manuscrito** in the project sidebar) for strictly read-only viewing inside LexScholar:

- **Self-configured local OAuth client.** Open **Google Docs** in the top bar and enter your own Google Cloud Desktop OAuth **Client ID** and **Client Secret** (no hosted LexScholar server or shared credentials). Saving validates locally without external calls and stores credentials in owner-only `google-docs-auth.json` (`0600`). Client secrets and OAuth tokens are never echoed back in HTTP responses, UI inputs, host logs, browser storage, or library ZIP exports.
- **Explicit Portuguese scope disclosure before consent.** Before connecting, the **Google Docs** panel explains in Brazilian Portuguese that: (a) Google's read-only permission (`https://www.googleapis.com/auth/documents.readonly`) technically covers all Google Docs readable by your Google account, (b) LexScholar only requests documents whose links you explicitly paste into a project, (c) LexScholar never edits Google Docs or lists/searches Google Drive files, and (d) reading a Google Doc never sends its text to any AI summary service.
- **On-demand in-memory reading only.** Pasting a Google Docs URL extracts and stores only the canonical document identifier (`ProjectGoogleDocs` in `workspace.sqlite`; excluded from library ZIP exports). Opening **Manuscrito** or clicking **Atualizar** fetches `GET https://docs.googleapis.com/v1/documents/{id}?includeTabsContent=true` live in memory (including all top-level tabs and nested child tabs, headings, paragraphs, lists, and tables), displays the document strictly read-only with a local last-read timestamp and a safe new-tab **Abrir no Google Docs** link, and **never persists manuscript text or titles to disk**. Switching projects, closing the viewer, unlinking, or disconnecting immediately clears the in-memory copy. Access tokens renew transparently while your grant remains valid; if renewal fails (`invalid_grant`), stale tokens are cleared while keeping your project link and OAuth client ready for reconnection.
- **Unlink vs. disconnect and revoke.** Clicking **Desvincular** and confirming removes only that project's link without altering the original Google Doc or disconnecting Google. Clicking **Desconectar Google** cancels any in-flight Google Docs read (`google_disconnected`), deletes `google-docs-auth.json` immediately, and sends a best-effort revocation request to Google; if Google does not confirm revocation (for example, while offline), local credentials are still removed and LexScholar advises revoking access manually at `https://myaccount.google.com/permissions`.

## Project notebook (**Caderno**)

Each research project has its own local notebook (**Caderno** in the project sidebar) for your own notes — separate from AI-generated summaries, and never sent to a summary provider or any external service:

- **Local, project-scoped storage.** Notes are stored only in the `ProjectNotes` table in `workspace.sqlite` inside your data directory, scoped strictly to one project: switching projects never shows another project's notes or drafts, and deleting a project removes its notes with it. Each note has a required title, a plain-text/Markdown-friendly body, zero or more PDF page citations, and creation and last-updated timestamps. Note titles, bodies, and citation labels are never written to host logs.
- **Safe structured rendering, zero raw HTML.** Reading a note renders headings (`#`/`##`/`###`), bullet lists (`-`/`*`), blockquotes (`>`), and paragraphs as safe structured blocks. Raw HTML or script-like text you type (for example a literal `<script>…</script>`) is displayed strictly as plain text — it is never executed or injected as markup.
- **Verified clickable PDF page citations.** When creating or editing a note, you can attach citations only to PDFs currently associated with that project, with a page number within that PDF's page count (duplicates for the same document and page are rejected, and invalid saves keep your draft). A saved citation opens the PDF at that exact page in a new browser tab (`/api/documents/{id}/content#page={n}`, `_blank`/`noopener`), leaving your workspace tab intact.
- **What happens when a cited PDF leaves the project or library.** Removing a cited PDF from the project keeps the note and its citation, discloses **"Removido deste projeto (disponível na biblioteca)"**, and the citation remains clickable to the PDF in the shared library. Permanently deleting the cited PDF from the library also keeps the note intact and editable, but the citation becomes non-clickable, labeled **"Documento excluído da biblioteca"**, while preserving the originally recorded filename and page number. You can keep editing the note's text (retaining that historical citation) or explicitly remove the stale citation; library deletion itself is never blocked by a note citation.
- **Included in library export.** **Exportar biblioteca** includes every project note in the ZIP whenever the library contains at least one PDF: structured metadata in `manifest.json` under `"notes"` (with each citation's resolved status and archive PDF path) plus a readable UTF-8 text file per note at `notes/<projectId>/<noteId>.md` (canonical UUID-only paths, never your note titles). Projects that own notes are included even if they currently have no associated PDFs, and `README.txt` distinguishes your researcher-authored notes from AI-generated summaries. As before, export still requires at least one PDF in the library — a workspace with notes but zero PDFs still reports an empty library.

## Grounded questions and answers (**Perguntas**)

LexScholar provides single-turn, citation-grounded Q&A (**Perguntas**) over your indexed PDFs across three scopes — **Projeto ativo**, **Documento**, and **Biblioteca** — reusing your local FTS5 search index and your configured AI provider (**Serviço de resumo**):

- **Local passage retrieval first, zero-evidence short-circuit.** When you ask a Brazilian Portuguese question (1–1,000 characters), LexScholar extracts searchable terms and retrieves candidate passages strictly from the local PDF text index within the selected scope, excluding documents pending deletion and never accessing linked read-only Google Docs manuscripts. If zero local passages match, LexScholar immediately discloses that no supporting passages were found without contacting any external AI provider and without saving an empty entry.
- **Explicit off-machine confirmation with exact passage preview.** When your configured AI provider is a remote/cloud service, LexScholar pauses before sending anything off-machine and displays the provider label, host, model, scope index coverage, and the exact list of PDF filenames and physical page numbers of the passages about to leave your computer. Confirming sends strictly those previewed passages (`approvedPassages` exact-set verification); cancelling preserves your draft. Local loopback endpoints (such as Ollama) proceed directly without an off-machine confirmation dialog.
- **Verified clickable citations & AI-assistance disclosure.** Answers are requested in Brazilian Portuguese and grounded strictly in numbered passages supplied for that question: only verified citations referencing supplied `(document, page)` pairs can become clickable `#page={n}` new-tab links (`_blank`/`noopener`), while any out-of-range or fabricated references are dropped and disclosed. Every answer displays an explicit AI-assistance notice, provenance (provider, host, model, timestamp, inspected passage/document counts), partial index-coverage disclosures (pending, failed, or image-only no-OCR pages), and zero raw HTML.
- **Persisted local history, deletion resilience & export.** Completed Q&A entries are stored locally in `QaEntries` in `workspace.sqlite` (never logging questions, passages, or answers), ordered newest first, and deleted individually only after explicit inline confirmation. Removing a cited PDF from a project marks its citation **"Removido deste projeto (disponível na biblioteca)"** (still clickable); permanently deleting a cited PDF from the library preserves the saved Q&A entry with a non-clickable **"Documento excluído da biblioteca"** label preserving original filename and page number. **Exportar biblioteca** (when the library has at least one PDF) includes all saved Q&A entries in `manifest.json` (`"questions"`) and UTF-8 `questions/<entryId>.md` files (UUID-only paths), clearly distinguished in `README.txt` from AI document summaries and researcher-authored notes.

## Email readings (**Leituras por e-mail**)

Email readings are sent from the workspace to one recipient address you choose. Setup needs your own Google Cloud **Desktop OAuth client ID and client secret**, the Gmail API enabled in that project, and the recipient address. LexScholar requests only Gmail's `gmail.send` permission; it can send messages but does not read, search, or delete mailbox messages. You enter the client details locally, and the secret is write-only in the setup screen. The credentials and tokens are kept in owner-only `<DataDirectory>/email-reading-auth.json` (mode `0600`).

Use a **separate Google Cloud project** for this email client when practical. Although LexScholar keeps email and read-only Google Docs credentials and consent separate, Google's programmatic OAuth revocation can revoke all scopes granted to a project. If the clients share a Google Cloud project, disconnecting email may therefore affect Google Docs authorization in that project too.

There are three separate consent decisions: Google grants Gmail send-only access; a cloud AI provider requires confirmation each time a reading is composed and sent (loopback/local AI skips that off-machine confirmation); and a daily schedule using cloud AI requires a separate recurring-consent choice. The schedule runs locally while LexScholar is open. If the host is off at the scheduled time, that day is skipped; restarting does not send missed readings later. At most one reading is attempted for the current local date.

If a send is marked **uncertain**, Gmail may already have accepted it. Check your inbox before you press send again; an explicit retry creates a new send attempt. The library ZIP export excludes `email-reading-auth.json`, email schedule and delivery metadata, recipient details, and email contents.

## Exporting and deleting

In the library, **Exportar biblioteca** downloads a ZIP containing the original PDFs, project and association metadata, roles, saved summaries (including readable text versions — including partial summaries of selected pages of large PDFs), project notes (`manifest.json` `"notes"` plus UTF-8 `notes/<projectId>/<noteId>.md`), and saved grounded Q&A entries (`manifest.json` `"questions"` plus UTF-8 `questions/<entryId>.md` — see **Perguntas** above). The derived local FTS5 search index is intentionally excluded: it is rebuildable by re-indexing locally (see above). Only projects linked to library PDFs or owning project notes or project-scoped Q&A entries are included. Export still requires at least one PDF in the library. Credentials and settings are not included. Check the browser's download: LexScholar cannot confirm it was saved to disk. The archive is for use outside LexScholar; there is no in-app restore. An unavailable document can prevent export.

To delete library documents, use **Selecionar para exclusão**, review the impact, and confirm **Excluir permanentemente**. This removes selected library PDFs, their project associations and saved summaries. Project notes citing a deleted PDF are kept (see **Caderno** above). Check the results: deletion can be incomplete and offer a retry. Removing a document from one project is a different action and retains the library PDF.

LexScholar retains a local deletion journal in `workspace.sqlite`, including original filenames, document and operation IDs, storage keys and deletion status, to track and recover the request. Even after the documents are deleted, the journal remains until you dismiss the completed result with **Dispensar resultado**. A result can only be dismissed after all documents in that request have been deleted; incomplete requests remain available for retry. Dismissing removes the journal records, but does not guarantee secure physical erasure.

Deleting a summary, library document, or the data directory does not remove original files you imported, downloads, exports, backups, other copies, or data already sent to external services. Deletion does not guarantee secure physical erasure. To back up, move or remove the entire local workspace, stop LexScholar and copy, move or delete its data directory yourself; protect any copies, especially `summary-provider.json` and `google-docs-auth.json`.

## Supported platforms and browsers

LexScholar supports **Linux (x86-64)** and **macOS (Apple Silicon / ARM64)** with **Firefox** and **Chromium**. PDFs are shown in the browser's own PDF viewer, so page navigation, zoom and page labels look and behave as they do in your browser.

### Prerequisites and launching

1. Install the native **ASP.NET Core 10 runtime** for your platform (`dotnet --list-runtimes` should list `Microsoft.AspNetCore.App 10.x`).
2. Extract the release archive for your platform (`linux-x64` or `macos-arm64`) to a directory on your computer.
3. From that extracted directory (or passing `--contentRoot <folder>`), start the local server and open `http://127.0.0.1:5000` in Firefox or Chromium:

   ```sh
   cd <extracted-folder>
   dotnet LexScholar.Server.dll
   ```

The default data directory (`$XDG_DATA_HOME/lexscholar`, or `~/.local/share/lexscholar`) and `LexScholar:DataDirectory` / `LexScholar:Port` options work the same way on both Linux and macOS.

### Verified environments

The platforms above are backed by recorded candidate verification rather than a minimum-version promise for untested systems (Intel Macs and Windows are not supported):

- **Automated dual-lane CI** ([run 47377674213](https://github.com/thyvini/lexscholar/actions/runs/47377674213), `release/0.5.3` @ `60d5f6f`): Ubuntu 24.04.5 LTS (`x86_64`) and macOS 15.8.2 (`arm64`) with ASP.NET Core `10.0.15` and Playwright Chromium (`1248`) and Firefox (`1555`). See [T008 evidence](../specs/012-extend-platform-support/evidence/t008-dual-lane-ci.md).
- **Physical Apple Silicon Mac smoke** (owner-attested, distinct from CI): macOS 26.6.2 (`ARM64`) with `.NET 10` and current Firefox and Chromium browsers against the `60d5f6f` macOS candidate archive. See [T009 evidence](../specs/012-extend-platform-support/evidence/t009-owner-smoke.md).

## Import limits

| Setting | Default | Meaning |
|---|---|---|
| `LexScholar:ImportLimits:MaxBytes` | 100,000,000 | Largest PDF you can import, in bytes. |
| `LexScholar:ImportLimits:MaxPages` | 2,000 | Most pages a PDF you import can have. |

Set them the same way as the data directory (for example `LexScholar__ImportLimits__MaxPages=500`). A value that is not a whole number, or is zero or negative, stops LexScholar from starting with an error naming the setting. Limits apply when importing: lowering a limit does not affect PDFs already in your library.

## Remaining limitations

There is no in-app project deletion, export restore, or recovery screen for documents reported as unavailable. Exporting or deleting in the app does not manage copies outside the workspace. Local search has no OCR (image-only pages are disclosed as unsearchable) and no Portuguese stemmer/semantic search — use `termo*` prefix search for inflections (see above).
