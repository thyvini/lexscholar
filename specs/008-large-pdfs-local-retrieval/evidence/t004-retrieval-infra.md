# Verification Evidence — F008 T004 (SQLite FTS5 RetrievalRepository & PdfText Full/Subset Extraction)

- **Branch**: `feat/f008-retrieval-infra`
- **Scope**: `src/LexScholar.Infrastructure/RetrievalRepository.fs`, `src/LexScholar.Infrastructure/PdfText.fs`, `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, `tests/LexScholar.Infrastructure.Tests/RetrievalRepositoryTests.fs`, `tests/LexScholar.Infrastructure.Tests/PdfTextTests.fs`, `tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj`.

## RED

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T004'
```

Result:
- `Falhou! total: 8, falhou: 4, concluído com êxito: 4, ignorados: 0` (all 4 new `T004` tests in `RetrievalRepositoryTests` and `PdfTextTests` failed against stubs).

## GREEN

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T004' --filter-trait 'Task=T002'
```

Result:
- `Aprovado! total: 32, falhou: 0, concluído com êxito: 32, ignorados: 0`.
- Verified BM25 ranking + deterministic tie-breakers, safe `SnippetSegment` parsing via ASCII RS/US markers, scope isolation (`Library | Project | Document`), pending-deletion exclusion, sanitized error codes, F011 `GetPageTexts` grounding loader, and `PdfText.extractAllPages` / `extractSelectedPages` on the real 101-page `too-long.pdf` fixture.

## Full Suite

- Verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T004` PR.

## Review round 1 (PR #262, `gpt-review` through the OpenCode provider)

The first review (`VERDICT: approve`, `COVERAGE: complete`) raised six P2
findings. Verdicts:

- **`markPending` kept stale pages searchable**: must fix. `markPending` now
  deletes the document's `DocumentPages` in the same mutation, so a pending
  document has no searchable text and the FTS triggers clear the index.
- **`saveIndexedPages` does not compare the page list with `PageCount`**:
  accepted risk. `PdfText.extractAllPages` is the only producer and always
  yields every physical page; a short list would show as a coverage count, not
  data loss, and F008 has no second caller.
- **`readSelected` maps every selection error to `DocumentUnavailable`**:
  accepted risk. Callers validate `PageSelection` first; the mapping keeps
  `PdfText`'s error surface at the two existing cases instead of adding one for
  a caller bug.
- **Library-scope test checked only `TotalHits`; no `Document` scope test**:
  must fix. Added exact snippet assertions (no RS/US marker leakage), a
  `RetrievalScope.Document` search, and a BM25 order test across pages of one
  document.
- **No `markPending` / re-save test**: must fix, covered by the new test
  (pending clears search and grounding text, reindex replaces it, backfill sees
  the document again).
- **Snippet assertions did not check segment text**: must fix, covered by the
  exact segment assertions.

GREEN after the fixes:
`Aprovado! total: 10, falhou: 0, ignorados: 0`
(`--filter-trait 'Task=T004'`). This machine has no `Microsoft.AspNetCore.App`
shared framework, so the full suite stays on CI.

## Review round 2 (PR #262, after the round-1 fixes)

Second review: `VERDICT: approve`, `COVERAGE: complete`, three P2 findings.

- **`saveIndexedPages` does not compare the list with `LibraryDocuments.PageCount`**:
  accepted risk. The only producer, `PdfText.readAll`, enumerates every physical
  page `1..NumberOfPages` or throws (the indexer then marks the document
  failed), so a short list is not reachable; a second producer would have to
  enforce the invariant.
- **`readSelected` maps every `PageSelection` error to `DocumentUnavailable`**:
  accepted risk, as in round 1: callers validate the selection before calling.
- **`getScopeCoverage`/`getDocumentIndex` ignore `IndexVersion` while
  `listPendingOrMissing` treats an older version as pending**: explicitly
  deferred. The schema enforces `IndexVersion >= 1` and
  `currentIndexVersion = 1`, so no stale version is representable yet. Bumping
  the version (F011) must update coverage and the document status in the same
  change; adding the comparison now would be unreachable code.
