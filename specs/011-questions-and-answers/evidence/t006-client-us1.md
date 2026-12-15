# T006 Evidence — Perguntas View, App Seam, and US1 Browser Journeys

## Scope delivered

- `src/LexScholar.Client/QuestionsView.fs` (registered in
  `LexScholar.Client.fsproj` after `NotebookView.fs`, before `App.fs`):
  the **Perguntas** main workspace with strictly zero raw HTML (every string
  renders through Bolero `text` only):
  - Scope selector: `Projeto ativo` (only when an active project is present),
    `Documento` with a PDF picker fed by the union of library and active
    project documents, and `Biblioteca`.
  - Question textarea with `Perguntar` / `Cancelar pergunta`, hint copy, and
    the inline validation/error line (`questions-error`) preserving the draft.
  - Unconfigured-provider notice (`questions-provider-not-configured`) with a
    direct `Configurar serviço de resumo` CTA that opens the existing F013
    `.provider-panel` in `App.fs` without touching `QuestionDraft`.
  - Zero-evidence notice (`questions-no-evidence`) with
    `Texts.questionsCoverageSummary`.
  - Cloud off-machine confirmation (`questions-confirmation`, alertdialog)
    showing `providerLabel`, `serviceHost`, `model`, the coverage summary,
    and the exact preview list (`fileName` + `Texts.pages [page]` per
    passage), with `Enviar e perguntar` / `Cancelar envio`.
  - History list (newest first) and selected-entry detail: AI-assistance
    notice, provenance (provider, host, model, `Texts.dateTime` timestamp,
    inspected passage/document counts), coverage summary, scope label,
    insufficient-evidence banner, dropped-citations notice, grounded points
    rendered with `text`, verified citations as `_blank`/`noopener` links for
    `Available | Unassociated` (with the `Unassociated` badge via
    `Questions.citationStatusText`) and non-clickable text with the
    `DocumentDeleted` badge otherwise, plus inline delete confirmation
    (`Excluir` → `Excluir permanentemente` / `Cancelar exclusão`).
- `src/LexScholar.Client/App.fs` thin seam, mirroring `NotebookApi` /
  `ShowNotebook` / `NotebookMsg`:
  - `State.Questions` + `State.ShowQuestions`; opening **Perguntas** clears
    `ShowLibrary`/`ShowRetrieval`/`ShowNotebook` and closes the Google Docs
    manuscript; opening Library/Retrieval/Notebook/Document/Manuscript
    clears `ShowQuestions`.
  - **Perguntas** sidebar button (`questions-open`) next to **Buscar** and
    **Caderno**; breadcrumb location for the questions view.
  - `QuestionsApi`: `GET /api/questions`, `POST /api/questions/ask` (CSRF
    token, caller `CancellationToken` for `CancelAsk`, parsing `201
    answered`, `200 no_evidence`, `409 confirmation_required` with preview
    passages, `409 provider_changed`, `503 summary_not_configured`, `429`,
    `400`/`502` etc. via `FailureTexts.questionsCode`), and
    `DELETE /api/questions/{id}` (CSRF token).
  - `questionsCommand` effect runner with a per-request cancellation-source
    map for `CancelAsk`; `SetActiveProject` and `ProviderConfigChanged`
    forwarded to `Questions` in `Ui.update` (project switch re-scopes and
    fences in-flight asks; a saved/removed provider cancels a stale ask or
    clears the unconfigured notice while preserving the draft).
  - Questions view refresh on open; document picker fed by library +
    project documents.
- `src/LexScholar.Client/wwwroot/app.css`: scoped `.questions-*` styles
  matching the notebook/retrieval tokens.
- `tests/LexScholar.Browser.Tests/QuestionsJourneyTests.fs` (registered in
  the Browser.Tests `.fsproj`, `Trait("Task", "T006")`, both Chromium and
  Firefox): US1 Journey 1 (unconfigured CTA preserves the typed question →
  configure cloud provider → cloud confirmation preview lists the exact
  filename/page for every passage → cancel preserves the draft → re-submit
  and confirm → Brazilian Portuguese answer, AI notice and provenance,
  literal `<script>` rendering with zero script execution/elements, and the
  `#page={N}` citation for the first previewed passage opening a new tab to
  `/api/documents/{id}/content#page={N}` without disturbing the workspace)
  and US1 Journey 2 (zero matching local passages → Portuguese no-evidence
  notice with coverage, 0 fake-AI requests, 0 history entries). Indexing is
  awaited with the deterministic `RetrievalIndexerAccess.waitForIdle`
  handshake; the citation click uses Playwright's popup wait plus the
  observed document-content request. No sleeps.
  - Browser selection uses the existing Notebook journey pattern
    (`[<Theory; InlineData "chromium"; InlineData "firefox">]`): `Ui.fs`
    has no `Ui.browsers` member, so `MemberData(nameof Ui.browsers)` from
    the task text does not exist in this codebase.
- `tasks.md` deliberately not modified, per the task instructions.

## RED

```
dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class '*QuestionsJourneyTests*'
```

Result before implementation: 4 total, 4 failed, 0 skipped (the
`questions-open` navigation did not exist; each Chromium/Firefox case timed
out waiting for the Perguntas view).

## GREEN

```
dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class '*QuestionsJourneyTests*'
```
Result: 4 total, 0 failed, 0 skipped (Chromium + Firefox, both journeys;
re-run after the final test cleanup with the same result).

```
dotnet build LexScholar.sln -c Release -warnaserror
```
Result: success, 0 warnings, 0 errors.

```
scripts/check.sh T006
```
Result: 78 total, 0 failed, 0 skipped (T006-tagged tests across suites).

## Limitations

- Browser journeys use the injected fake chat service; they prove the
  client/server preview handshake, draft preservation, safe rendering, and
  citation targeting, not a real model's Portuguese quality.
- The confirmation is an alertdialog-styled region (like the notebook
  delete confirmation), not a native `<dialog>` element.
