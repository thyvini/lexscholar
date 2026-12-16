# T010 Evidence — Server lifecycle, tri-handler isolation, disconnect cleanup, cascade, export exclusion, zero-content logging

## Scope delivered

Test-only slice. No production changes.

- `tests/LexScholar.Server.Tests/EmailLifecycleIsolationTests.fs`
  (`[<Trait("Task", "T010")>]`, 6 tests), registered in
  `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.
  All three fakes (`summaryHandler`, `googleHandler`, `emailHandler`) are
  injected simultaneously where isolation is under test:
  1. **Tri-handler isolation** — Google Docs connect/link/read/disconnect
     touch only the Google fake; Gmail connect/send/schedule touch only the
     email fake plus exactly the one composed AI call on the summary fake.
     The other vault's bytes are asserted byte-identical across each
     operation, and the Google Docs link/schedule survive the opposite
     handler's disconnect.
  2. **Project cascade** — deleting one delivery removes exactly that entry;
     storage-level project removal cascades only that project's schedules
     and deliveries (foreign-key check clean), while the neighbouring
     project and the Gmail connection survive; the deleted project's
     schedule route answers `404 project_not_found`.
  3. **No sources on tick** — removing the only document and its saved
     summary makes the deterministic scheduler tick record
     `no_sources` (`lastSkipReason`, local date claimed) with zero AI,
     Gmail, and Google calls and no delivery.
  4. **Disconnect cleanup** — disconnect during a held in-flight send
     (fake-chat `Waiting`/`Cancelled` handshakes, no sleeps) cancels the
     run before any Gmail submission (`409 email_not_connected`, no
     delivery recorded), disables every schedule, deletes only the
     email vault, attempts one best-effort revoke with the refresh token,
     and leaves the Google Docs vault and the AI provider file
     byte-identical.
  5. **Export exclusion** — a real library ZIP export (asserted to contain
     a PDF) after a real accepted send, an enabled schedule, and a Google
     Docs link carries no auth file, schedule/delivery rows, tokens,
     client secrets, full or masked recipient, reading text, or Google
     Docs material in entry names or non-PDF entry contents.
  6. **Zero-content logging / exactly-once** — an uncertain (HTTP 500)
     send makes exactly one Gmail submission, recorded once as
     `uncertain`/`gmail_ambiguous`, and later reads/schedule writes cause
     no retry. Across the flow, the reading text, PDF text, saved-summary
     text, full recipient, and email secrets appear in no HTTP response
     and no captured host log line (case-insensitive); on disk the reading
     exists nowhere and each email secret/full recipient exists in exactly
     one file — the owner-only email vault.

Previous session was interrupted by a host restart after writing the test
file and its `.fsproj` entry; this resumed session re-confirmed the on-disk
state (`git status`: only the `.fsproj` modification and the new test file),
rebuilt, and re-ran the suite rather than trusting the earlier 6/6 report.

## Sensitivity check

T010 tests behaviour already delivered by T005/T006/T009, so per repo
workflow it is verified by a mutation instead of a new RED: the call to
`disableAllSchedules` in `EmailReadings.disconnectEmail`
(`src/LexScholar.Application/EmailReadings.fs`) was temporarily replaced
with `0` (uncommitted), and the class was re-run:

```
timeout 90 dotnet test --no-build --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*EmailLifecycleIsolationTests*'
# with mutation: total: 6, passed: 5, failed: 1
# (the disconnect-cancels-in-flight test: disabledSchedules/schedule-disabled assertions)
```

The mutation was reverted with `git checkout --` (production tree clean)
before the final GREEN/build runs below.

## GREEN

```
dotnet build tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release -m:1
# Compilação com êxito. 0 Aviso(s), 0 Erro(s)

timeout 90 dotnet test --no-build --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*EmailLifecycleIsolationTests*'
# total: 6, passed: 6, failed: 0, skipped: 0

dotnet build LexScholar.sln -c Release -warnaserror -m:1
# Compilação com êxito. 0 Aviso(s), 0 Erro(s)

timeout 90 dotnet test --no-build --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*EmailLifecycleIsolationTests*'
# re-run after the sensitivity revert + full build: total: 6, passed: 6, failed: 0, skipped: 0
```

## Limitations

- Fake services only; no real Gmail/Google Docs/AI traffic.
- Project deletion is exercised at storage level (no HTTP project-delete
  route exists; same steps as the F011 cascade test).
- Browser journeys are T011; `tasks.md` ticking and docs reconciliation
  are lead-owned (T012).
