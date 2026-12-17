# Evidence: F009 T003 — SQLite Migration, Repository, and Owner-Only 0600 Email Auth Store

- **Task**: `T003` (`$18h`)
- **Branch**: `feat/f009-email-persistence`
- **Files**:
  - `src/LexScholar.Infrastructure/WorkspaceDb.fs` (`EmailReadingScheduleRow`/`EmailReadingDeliveryRow` + model configuration)
  - `src/LexScholar.Infrastructure/Migrations/20261215000000_EmailReadings.fs`
  - `src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs` (updated)
  - `src/LexScholar.Infrastructure/EmailReadingRepository.fs`
  - `src/LexScholar.Infrastructure/EmailReadingAuthStore.fs`
  - `src/LexScholar.Infrastructure/LexScholar.Infrastructure.fsproj` (registrations)
  - `tests/LexScholar.Infrastructure.Tests/EmailReadingPersistenceTests.fs` (+ `.fsproj`)
  - Mechanical migration-enumeration updates in `WorkspaceDbTests.fs`, `DocumentSchemaTests.fs`, `WorkspaceStartupTests.fs` (new migration id, table count 17→19, history count 9→10)

## What was delivered

- **Migration `20261215000000_EmailReadings`**: `EmailReadingSchedules` (PK `ProjectId`, FK → `ResearchProjects(Id) ON DELETE CASCADE`, consent snapshot columns, `LastFiredLocalDate`, nullable `LastSkipReason TEXT NULL` with a CHECK restricting it to the four sanitized wire values) and `EmailReadingDeliveries` (PK `Id`, FK cascade, status/trigger/source-count CHECKs) plus index `IX_EmailReadingDeliveries_ProjectId_AttemptedUtc_Id` on `(ProjectId, AttemptedUtc, Id)`. No table stores reading/email body, HTML, PDF text, full recipient, or OAuth secrets — delivery rows carry only `RecipientMasked` and metadata.
- **`EmailReadingRepository`** (all mutations under `LibraryCoordination.Mutation`): `projectExists`, schedule `findSchedule`/`upsertSchedule` (existing row keeps its `CreatedUtc`)/`deleteSchedule`/`listEnabledSchedules`, `tryClaimScheduleDate` (true only when the local date differs, so restarts/repeated ticks cannot duplicate), `setLastSkipReason`, `disableAllSchedules` (disables all enabled schedules, clears consent snapshots, retains `LastFiredLocalDate`, returns the disabled count), and delivery `insertDelivery`/`listDeliveries` (`AttemptedUtc DESC, Id ASC`)/`findDelivery`/`deleteDelivery` (project-scoped, exactly one row). Rows are decoded fail-closed (`InvalidDataException` on unknown status/trigger/skip-reason, invalid time/timezone, or a partial consent snapshot) and validated before writing.
- **`EmailReadingAuthStore`**: separate `<DataDirectory>/email-reading-auth.json` (`version: 1`, client id/secret, `recipientEmail`, optional `tokens`), atomic temp-file (mode `0600`) + flush + rename, malformed/invalid files (bad JSON, unsupported version, invalid recipient, tokens without the exact `gmail.send` scope) deleted and treated as unconfigured, stale `email-reading-auth.json.*.tmp` cleaned on read/delete. It never reads, writes, or deletes `google-docs-auth.json`; `storeFor` returns the T002 `EmailReadingAccess.EmailAuthStore` capability. Neither table nor the auth file is touched by library export code (no export changes; T010 asserts absence in archives).

## Verification

- **RED**: `timeout 60 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class '*EmailReadingPersistenceTests*'`
  Result: failed to compile — `EmailReadingRepository`/`EmailReadingAuthStore` units did not exist yet.
- **GREEN (targeted)**: same command. Result: `total: 5, falhou: 0, concluído com êxito: 5, ignorados: 0` — migration schema/columns/`LastSkipReason` nullability/FK cascade/index, schedule CRUD + skip-reason set/clear + claim idempotence + disable-all + project cascade, delivery metadata-only CRUD + ordering + single-row delete + cascade, auth-store `0600` roundtrip/delete/corruption/wrong-scope, and isolation from `google-docs-auth.json` (byte-identical after email read/save/delete).
- **GREEN (full Infrastructure suite)**: `timeout 60 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release`
  Result: `total: 223, falhou: 0, concluído com êxito: 223, ignorados: 0` (includes the pre-existing snapshot-match tests, confirming the EF model matches the updated snapshot).
- **GREEN (server startup migrations)**: `timeout 60 dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*WorkspaceStartupTests*'`
  Result: `total: 5, falhou: 0, concluído com êxito: 5, ignorados: 0`.
- **GREEN (solution build)**: `dotnet build LexScholar.sln -c Release -warnaserror`
  Result: `Compilação com êxito. 0 Aviso(s), 0 Erro(s)`. (An earlier attempt wrapped in `timeout 120` was killed mid-build with MSB4166 node-termination errors; rerun unwrapped completed cleanly.)

## Not covered here (later tasks)

Gmail HTTP clients (T004), send/schedule workflows composing this repository (T005), HTTP surface (T006), scheduler host wiring (T009), and export-exclusion assertions (T010). `tasks.md` is intentionally not edited by this slice, and no PR was opened (lead rebases and opens it).
