# Verification Evidence — F011 T007 (LibraryExport Q&A Inclusion)

- **Branch**: `feat/f011-qa-export`
- **Card**: `$188`
- **Scope**: `src/LexScholar.Infrastructure/LibraryExportSnapshot.fs`, `src/LexScholar.Infrastructure/LibraryExport.fs`, `tests/LexScholar.Server.Tests/LibraryExportQaTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`, additive manifest-field expectations in `tests/LexScholar.Server.Tests/LibraryExportContractTests.fs` and `tests/LexScholar.Infrastructure.Tests/LibraryExportNoteTests.fs`. `tasks.md` intentionally untouched.

## RED

Command:
```sh
dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-trait 'Task=T007'
```

Result:
- New `LibraryExportQaTests` written first against the F010 notes pattern: **4 failed / 12 passed** of 16 tagged `T007` in the assembly. The one new test already green was the preserved `>= 1` PDF `EmptyLibrary` gate; the manifest/markdown, Q&A-only project inclusion, untrusted-question-path, and fail-closed payload tests failed because Q&A entries were not yet loaded or emitted.

## GREEN

Commands:
```sh
dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-trait 'Task=T007'
dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-trait 'Task=T008'
dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class 'LexScholar.Infrastructure.Tests.LibraryExportNoteTests'
dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Server.Tests.LibraryExportContractTests'
dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --no-build --filter-class 'LexScholar.Infrastructure.Tests.LibraryExportSnapshotTests' --filter-class 'LexScholar.Infrastructure.Tests.LibraryExportSummaryTests'
dotnet build LexScholar.sln -c Release -warnaserror
```

Result:
- `Task=T007` (Server.Tests): **16 passed, 0 failed, 0 skipped**, including the 5 new `LibraryExportQaTests`: deterministic `(createdUtc, id)` ordering with exact additive `manifest.json` `"questions"` fields (scope/projectId/documentId/scopeDocumentFileName/question/insufficientEvidence/droppedCitationsCount/createdUtc/markdownPath/coverage/provenance/points with resolved citations); dynamic citation status (`available` and `unassociated` with `pdfPath`, `document_deleted` with `pdfPath = null` and the snapshotted filename preserved); UTF-8 no-BOM `questions/{id:D}.md` files with the Brazilian Portuguese AI-assistance header, provenance, question, grounded points, and coverage disclosure; `README.txt` distinguishing AI Q&A (`questions/`) from AI summaries (`summaries/`) and researcher-authored notes (`notes/`); a Q&A-only project (0 PDFs) included in exported projects when the library has `>= 1` PDF elsewhere; a 0-PDF library with Q&A entries still returning `EmptyLibrary`; untrusted question text (`../evil/<script>…`) never leaking into ZIP paths (UUID-only paths, text only inside the markdown/manifest); and malformed `QaEntries.PayloadJson` failing closed (`InvalidDataException` from `LibraryExportSnapshot.capture`, `ExportFailed` from `LibraryExport.build`).
- `Task=T008` (Server.Tests, F010 re-check): **9 passed, 0 failed, 0 skipped**.
- `LibraryExportNoteTests` (Infrastructure.Tests): **5 passed, 0 failed, 0 skipped** (with the additive `"questions"` manifest-field expectation).
- `LibraryExportContractTests` (Server.Tests): **2 passed, 0 failed, 0 skipped**.
- `LibraryExportSnapshotTests` + `LibraryExportSummaryTests` (Infrastructure.Tests): **5 passed, 0 failed, 0 skipped**.
- Build: **0 warnings, 0 errors** (`dotnet build LexScholar.sln -c Release -warnaserror`).

## Notes

- Q&A entries are decoded inside the existing single deferred WAL read transaction via `QaEntryRepository.decodeRow`, so a corrupt payload aborts the whole snapshot (fail-closed, mirroring F010 notes) instead of silently dropping entries.
- `QaEntries.ProjectId` is unioned into exported projects alongside associations and note-owning projects, so a project owning only Q&A entries stays resolvable in `manifest.json`; the `>= 1` library PDF (`EmptyLibrary`) gate is unchanged.
- Citation status is resolved against the snapshot alone: project-scoped entries mirror notes (`available`/`unassociated` with `pdfPath`, `document_deleted` with `pdfPath = null`); library/document-scoped entries are `available` whenever the document is present in the snapshot.
- Full dual-lane native CI (`linux-x64` + `macos-arm64`) runs on the PR after the lead rebases onto `release/0.9.0`; this commit is local only (no push, no PR).
