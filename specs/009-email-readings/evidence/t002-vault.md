# Evidence: F009 T002 — Isolated Gmail Send-Only OAuth Vault and Run Cancellation

- **Task**: `T002` (`$18g`)
- **Branch**: `feat/f009-email-vault`
- **Files**:
  - `src/LexScholar.Application/EmailReadingAccess.fs` (+ `src/LexScholar.Application/LexScholar.Application.fsproj`)
  - `tests/LexScholar.Application.Tests/EmailReadingAccessTests.fs` (+ `tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj`)

## What was delivered

The Gmail send-only application vault, fully separate from the F007/F013 vaults:

- Capability record `EmailAuthStore { Read; Save; Delete }` (implemented by T003) and a
  single-lock `Vault` (SemaphoreSlim gate + separate `runSync` lock for run registration).
- `getStatus`: masked recipient only (`RecipientEmail.mask`), never the full address or
  the client secret; `Connected` only when tokens are stored.
- `saveClient`: F007-cloned client-identity rules via the pure
  `GoogleOAuthClientRules.validate` (same-ID retention of secret/tokens including a
  recipient-only change; changed-ID requires a secret, clears tokens, clears the
  pending auth and cancels in-flight runs), plus Domain `RecipientEmail.create`
  validation mapped to `EmailClientValidationError.InvalidRecipient`.
- `startAuthorization` / `completeAuthorization`: in-memory 10-minute single-use
  `PendingAuth` with PKCE `S256` (verifier/challenge from the pure Domain helpers),
  `FixedTimeEquals` state check, `gmail.send`-only authorization URL, the `redirectUri`
  passed in by the caller (Application never derives it), consent-denial consuming the
  state, and rejection of exchanged tokens without the exact `gmail.send` scope.
- `prepareSend`: short locked section (read tokens + `BeginRun` registration) with the
  gate released before any refresh await — so `disconnect` during an in-flight refresh
  is never blocked behind it and the already-registered run is cancelled by it.
  Pre-submission silent refresh within 5 minutes of expiry; blank refreshed
  refresh-token retains the previous one; `invalid_grant` clears only the tokens
  (`AuthorizationExpired`, client + recipient kept); other refresh failures are
  `ServiceUnavailable` with tokens retained; a vault-ended run reports `Disconnected`
  and saves nothing. On success the `SendRun` is transferred to the caller inside
  `PreparedSend` (the caller disposes it); on every error path it is disposed here.
- `disconnect`: cancels runs, deletes the store and clears pending auth under the
  lock, then best-effort revokes the refresh token outside the lock; reports whether
  revocation was confirmed (`true` when no token was stored).
- `EndRuns` snapshots and clears the run list under `runSync` first, then cancels
  every snapshotted source outside the lock — a cancellation callback that disposes
  its own run inline (removing itself from the list) can neither mutate the
  collection being enumerated nor deadlock on `runSync`. `SendRun` additionally
  caches the `CancellationToken` struct at construction, because a callback that
  disposes the source inline makes the `source.Token` getter throw
  `ObjectDisposedException` afterwards, while a copied token still reports
  `IsCancellationRequested` correctly.

## Diagnosis of the hang

The RED-stage stub `prepareSend` returned `Error NotConnected` without ever calling
the OAuth `Refresh` capability, so the `disconnect during an in-flight refresh`
test's `entered` handshake (`TaskCompletionSource` completed by the fake refresh)
never fired and the test awaited it forever — zero tests completed. Implementing
the real vault (refresh called outside the gate, run registered before the await)
removes the hang. An intermediate GREEN attempt then failed 1/6 with
`ObjectDisposedException` from `SendRun.get_Token` when the test read
`run.Token.IsCancellationRequested` after its inline-dispose callback had disposed
the source during `EndRuns`; caching the token struct in `SendRun` fixed that.

## Verification

- **RED**: `timeout 15 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class '*EmailReadingAccessTests*'`
  Result: timed out after 15s with 0 tests completed (stub `prepareSend` never calls
  `Refresh`, so the disconnect-during-refresh handshake never completes).
- **GREEN (targeted)**:
  `timeout 15 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class '*EmailReadingAccessTests*'`
  Result: `total: 6, falhou: 0, concluído com êxito: 6, ignorados: 0, duração: 2s` —
  passes cleanly in under 5s of test duration, including the inline-dispose
  snapshot-before-cancel disconnect test and the disconnect-during-refresh test.
- **GREEN (full Application suite)**:
  `dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release`
  Result: `total: 93, falhou: 0, concluído com êxito: 93, ignorados: 0`.
- **GREEN (solution build)**: `dotnet build LexScholar.sln -c Release -warnaserror`
  Result: `Compilação com êxito. 0 Aviso(s), 0 Erro(s)`.

## Review fixes (PR #302, gpt-review P1/P2)

- The refresh-save locked section now returns the current stored recipient
  (`current.Recipient`), so a recipient-only `saveClient` update during the
  unlocked refresh await is respected instead of sending to the stale
  pre-refresh snapshot.
- `oauth.Exchange` and `oauth.Refresh` are now awaited (`return!` for the
  call) inside `try ... with`, so a faulted/cancelled OAuth task (e.g.
  `OperationCanceledException` when `disconnect` cancels the run token) is
  caught and mapped cleanly (`Disconnected` when the vault ended the run,
  otherwise `ServiceUnavailable`/`Failed`) instead of escaping unhandled.
  `oauth.Revoke` already awaited inside its `try ... with`.
- `EndRuns` increments `generation` inside `lock runSync`, together with
  snapshotting and clearing `runs` (matching F007).
- The disconnect-during-refresh handshake await (and the other new
  handshakes) is bounded with `.WaitAsync(TimeSpan.FromSeconds 5.0)` so a
  regression fails fast instead of hanging.

- **RED (review-fix tests)**: `timeout 60 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class '*EmailReadingAccessTests*'`
  Result: `total: 8, falhou: 2, concluído com êxito: 6, ignorados: 0` — the
  recipient test saw the stale `pesquisador@exemplo.org` instead of
  `novo@exemplo.org`, and the refresh-cancellation test faulted with an
  unhandled `TaskCanceledException` escaping `prepareSend`.
- **GREEN (targeted, after the fixes)**:
  `timeout 60 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release --filter-class '*EmailReadingAccessTests*'`
  Result: `total: 8, falhou: 0, concluído com êxito: 8, ignorados: 0`.
- **GREEN (full Application suite)**:
  `timeout 60 dotnet test --project tests/LexScholar.Application.Tests/LexScholar.Application.Tests.fsproj -c Release`
  Result: `total: 95, falhou: 0, concluído com êxito: 95, ignorados: 0`.
- **GREEN (solution build)**: `dotnet build LexScholar.sln -c Release -warnaserror`
  Result: `Compilação com êxito. 0 Aviso(s), 0 Erro(s)`.

## Not covered here (later tasks)

SQLite + `0600` auth-file persistence (T003), Gmail HTTP clients (T004),
send/schedule workflows (T005), HTTP surface (T006). T002 is ticked in
`specs/009-email-readings/tasks.md`.
