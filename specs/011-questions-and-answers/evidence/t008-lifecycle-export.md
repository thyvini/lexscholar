# Evidence: F011 T008 — Server Lifecycle Resilience, Privacy, Google Docs Isolation & Export Integration Tests

- **Task**: `T008` (`$189`)
- **Branch**: `feat/f011-qa-lifecycle` (against `release/0.9.0`)
- **Files**:
  - `tests/LexScholar.Server.Tests/QuestionsLifecycleExportTests.fs` (+ `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`)

## Verification

- **GREEN**:
  - Command: `PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*QuestionsLifecycleExportTests*'`
  - Result: `total: 6, falhou: 0, concluído com êxito: 6, ignorados: 0` (9.7s, 0 build warnings/errors).
  - Covers:
    1. PDF removed from project (`unassociated`, clickable `contentUrl`, valid `pdfPath` in export).
    2. Permanent library deletion (`document_deleted`, `contentUrl = null`, snapshotted filename/page preserved, deletion completes cleanly, export records `document_deleted` with `pdfPath = null` and `questions/{id}.md`).
    3. Storage-level project deletion cascades project-scoped Q&A only while library-scoped and document-scoped Q&A remain intact.
    4. Strict Google Docs isolation (`no_evidence` with 0 calls to both `fakeChat` and `fakeGoogle`).
    5. Local loopback endpoint auto-proceeds with `confirmSend = false`.
    6. Zero-content logging across `no_evidence`, `confirmation_required`, `answered`, `GET`, and `DELETE` via `CapturingProvider` (0 log entries containing question, PDF page text, or AI answer sentinels).
- **CI**: Verified on PR against `release/0.9.0` (`linux-x64` + `macos-arm64` full suite + `gpt-review`).
