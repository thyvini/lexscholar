# Verification Evidence — F008 T003 (SQLite FTS5 Migration, Triggers & Deletion Cascade)

- **Branch**: `feat/f008-retrieval-schema`
- **Scope**: `src/LexScholar.Infrastructure/Migrations/DocumentRetrievalIndex.fs`, `src/LexScholar.Infrastructure/WorkspaceDb.fs`, `src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`, `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj`, `src/LexScholar.Infrastructure/LibraryDeletionRepository.fs`, `tests/LexScholar.Infrastructure.Tests/DocumentRetrievalSchemaTests.fs`, `tests/LexScholar.Infrastructure.Tests/DocumentSchemaTests.fs`, `tests/LexScholar.Infrastructure.Tests/WorkspaceDbTests.fs`, `tests/LexScholar.Server.Tests/WorkspaceStartupTests.fs`.

## RED

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T003'
```

Result:
- `Falhou! total: 14, falhou: 3, concluído com êxito: 11, ignorados: 0` (all 3 new `DocumentRetrievalSchemaTests` failed because `DocumentIndexStates`, `DocumentPages`, and `DocumentPagesFts` did not yet exist).

## GREEN

Command:
```sh
XDG_DATA_HOME=/tmp/xdg TESTINGPLATFORM_TELEMETRY_OPTOUT=1 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj --configuration Release --no-build --filter-trait 'Task=T003' --filter-trait 'Task=T010' --filter-trait 'Task=T025'
```

Result:
- `Aprovado! total: 37, falhou: 0, concluído com êxito: 37, ignorados: 0`.
- Verified `unicode61 remove_diacritics 2` diacritic-insensitive search, quoted phrases, prefixes, `TR_DocumentPages_AI/AD/AU` trigger synchronization, `ON DELETE CASCADE` from `LibraryDocuments`, FTS5 `integrity-check`, and `HasPendingModelChanges() = false`.

## Full Suite

- Verified via GitHub Actions dual-lane native CI (`linux-x64` + `macos-arm64`) on the `T003` PR.
