# Verification Evidence — F008 T011 (Backfill, Deletion-Race, Export/Log Hygiene & F011 Port)

- **Branch**: `feat/f008-retrieval-hygiene`
- **Scope**: `tests/LexScholar.Server.Tests/TestHarness.fs` (`configureBuilder` hook invoked before `Program.create`), `tests/LexScholar.Server.Tests/RetrievalHygieneTests.fs`.

## What the T011 tests prove

- Startup backfill: pre-existing unindexed PDFs are indexed after `TestHarness.Start`/`host.StartAsync()` returns while extraction is still held open (`entered`/`release` handshake, `Assert.False(release.Task.IsCompleted)`), and the pending-deletion document gets a 404 plus zero direct SQLite rows in `DocumentIndexStates` and `DocumentPages`.
- Mid-indexing deletion: a pre-indexed document has a matching `DocumentPagesFts` row before deletion; deleting it together with the held mid-indexing document cancels extraction (`Assert.True(cancelled)`), drops both documents' state/page rows and the FTS token count to 0, passes `INSERT INTO DocumentPagesFts(DocumentPagesFts) VALUES('integrity-check')`, and yields zero search hits.
- Export/log hygiene: `CapturingProvider` is registered via `configureBuilder` (before `Program.create` resolves the `LexScholar.RetrievalIndexer` logger) and actually captures the indexer's warning from a third document whose extraction deliberately fails (`Assert.NotEmpty(logs.Lines)` plus the warning/doc-id assertions), while no captured line contains the query canary, PDF text canaries, or the failure canary. The export ZIP positively contains `manifest.json`, both project `.pdf` entries, and the seeded summary `.txt` entry (`summaries/{projectId:D}/{doc1:D}.txt` via `SummaryRepository.save`), with zero derived index/fts/pages entries and zero PDF text canaries in non-PDF entries.
- F011 port: `Retrieval.search` over the project scope returns coverage (`TotalDocuments`/`IndexedDocuments`/`PendingDocuments`/`FailedDocuments` = 2/2/0/0), hits in deterministic BM25/document/page order across repeated searches, and `Retrieval.loadPassages` grounds both passages.

## GREEN

Command:

```sh
PATH=/tmp/opencode/dotnet:$PATH scripts/check.sh T011
```

Result: build passes with `-warnaserror` (0 warnings, 0 errors); `Tests: 17 total, 0 failed, 0 skipped.`

## Sensitivity (RED)

Temporarily (uncommitted) replaced the `onFailure` warning in `src/LexScholar.Server/Endpoints.fs` with a no-op and re-ran `PATH=/tmp/opencode/dotnet:$PATH scripts/check.sh T011`: exit 1, 1 failed — the export/log-hygiene test failed with `Assert.Contains() Failure: Filter not matched in collection` because the captured logs contained other host lines but no `Local retrieval indexing failed for document …` warning. Reverted `Endpoints.fs` (`git checkout --`) and re-ran the same command for the GREEN result above. This proves the new tests fail when the captured warning is absent, rather than passing vacuously on log absence.
