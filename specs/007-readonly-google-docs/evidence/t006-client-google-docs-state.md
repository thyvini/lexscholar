# Evidence: T006 — Client Elmish Google Docs State Machine & Portuguese Copy

## Scope

- Implemented `src/LexScholar.Client/GoogleDocs.fs` (pure Elmish state machine for top-bar Google Docs connection panel, Desktop OAuth client ID/secret draft with `ConnectionBusy` guards and secret wiping on close/save, `/?google=connected|denied|failed` return notices, per-project link metadata and local `GoogleDocUrl.extractId` validation, on-demand in-memory read opening with immediate clearing of `GoogleDocContent` on project change, close, unlink, or disconnect, nested tab flattening and selection, **Atualizar** double-submit guard, inline unlink confirmation, and distinct confirmed/unconfirmed disconnect revocation notices).
- Added Brazilian Portuguese copy and all 4 items of FR-001 scope disclosure in `src/LexScholar.Client/Texts.fs`, and error/notice mappings in `src/LexScholar.Client/FailureTexts.fs`.
- Registered `GoogleDocs.fs` in `src/LexScholar.Client/LexScholar.Client.fsproj` and added fast Elmish state tests (`Trait("Task", "T006")`) in `tests/LexScholar.Browser.Tests/GoogleDocsStateTests.fs` (registered in `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`).

## Verification

- Local build (`dotnet build tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v m -nr:false`): **0 warnings, 0 errors**.
- Note: Local host lacks `Microsoft.AspNetCore.App` shared runtime; full `LexScholar.Browser.Tests` (`Task=T006` + full suite) executes in dual-lane CI (`linux-x64` + `macos-arm64`) on the `T006` PR (`build-and-test`).
