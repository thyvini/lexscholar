# Evidence: T008 — Confirmed Unlink & Disconnect/Revoke Flows (US2)

## Scope

- Verified inline unlink confirmation (preserving the Google connection and other projects' links, cancelling/dropping late reads, recoverable on failure) and disconnect/revoke flows (cancelling held reads with `409 google_disconnected`, deleting `<DataDirectory>/google-docs-auth.json`, submitting best-effort `POST https://oauth2.googleapis.com/revoke`, idempotent repeated disconnect, and distinct confirmed vs. unconfirmed remote revocation Portuguese notices linking to `https://myaccount.google.com/permissions`).
- Added dedicated US2 server contract tests (`Trait("Task", "T008")`) in `tests/LexScholar.Server.Tests/GoogleDocsContractTests.fs` (including held-read cancellation via `FakeGoogleDocsService.WaitUntilCancelled` + `Waiting`/`Cancelled` handshakes and unreachable revocation `503 -> revoked: false`).
- Added dedicated US2 Elmish state tests (`Trait("Task", "T008")`) in `tests/LexScholar.Browser.Tests/GoogleDocsStateTests.fs`.

## Verification

- Local build (`LexScholar.Server.Tests` + `LexScholar.Browser.Tests` with `-warnaserror`): **0 warnings, 0 errors**.
- Full dual-lane CI (`linux-x64` + `macos-arm64`) executing all `Task=T008` server contract and Elmish tests on the `T008` PR (`build-and-test`).
