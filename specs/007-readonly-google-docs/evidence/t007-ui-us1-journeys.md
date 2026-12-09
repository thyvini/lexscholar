# Evidence: T007 — Google Docs UI Wiring & US1 Chromium/Firefox Journeys

## Scope

- Wired `GoogleDocsApi`, top-bar **Google Docs** toggle/panel (all 4 FR-001 Portuguese scope-disclosure statements, `novalidate` OAuth client form, Connect/Disconnect actions), startup `/?google=` query stripping, project sidebar **Manuscrito** section (link form, replace-link form, open button, inline unlink confirmation), and main-area read-only multi-tab manuscript viewer (title, read-only badge, local last-read timestamp, **Atualizar**, safe `_blank`/`noopener` **Abrir no Google Docs** link, nested tab navigation, plain Bolero `text` rendering of headings/paragraphs/lists/tables, zero AI summary controls) in `src/LexScholar.Client/App.fs` and `src/LexScholar.Client/wwwroot/app.css`.
- Linked `FakeGoogleDocsService.fs` and added Chromium + Firefox US1 browser journeys (`Trait("Task", "T007"); Trait("Category", "Browser")`) in `tests/LexScholar.Browser.Tests/GoogleDocsJourneyTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`).

## Verification

- Local build (`dotnet build tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v m -nr:false`): **0 warnings, 0 errors**.
- Note: Local host lacks `Microsoft.AspNetCore.App` shared runtime; full Chromium and Firefox Playwright journeys (`Task=T007` + full suite) execute in dual-lane CI (`linux-x64` + `macos-arm64`) on the `T007` PR (`build-and-test`).
