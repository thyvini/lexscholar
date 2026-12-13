# Verification Evidence — F008 T007 (US1 Search UI Wiring & Chromium/Firefox Journeys)

- **Branch**: `feat/f008-retrieval-ui`
- **Scope**: `src/LexScholar.Client/App.fs`, `src/LexScholar.Client/wwwroot/app.css`, `tests/LexScholar.Browser.Tests/RetrievalJourneyTests.fs`, `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`.

## GREEN

Command:
```sh
PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj --configuration Release --no-build --filter-class 'LexScholar.Browser.Tests.RetrievalJourneyTests'
```

Result:
- `Aprovado! total: 2, falhou: 0, concluído com êxito: 2, ignorados: 0` (Chromium and Firefox).
- Verified diacritic-insensitive quoted phrase search across project and shared library, highlighted `<mark>` snippet segments, clickable `_blank`/`noopener` `#page=N` links, explicit Portuguese image-only/no-OCR disclosure, and permanent library deletion removing the document from subsequent searches.

## Full Suite

- Verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T007` PR.
