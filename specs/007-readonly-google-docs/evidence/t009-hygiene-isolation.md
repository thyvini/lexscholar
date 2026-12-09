# Evidence: T009 — Zero-Persistence, Log/ZIP/Storage Hygiene & AI-Isolation Verification (US2)

## Scope

- Added comprehensive security, zero-persistence, export-exclusion, and AI-isolation server contract test (`Trait("Task", "T009")`) in `tests/LexScholar.Server.Tests/GoogleDocsContractTests.fs` verifying:
  1. Zero manuscript title or body text persisted anywhere in `workspace.sqlite` or the workspace data directory after linking and reading.
  2. Zero `clientSecret`, `code`, `accessToken`, `refreshToken`, or manuscript text in HTTP responses, `CapturingProvider` host logs, or `POST /api/library/export` ZIP archives (which also exclude `google-docs-auth.json` and `ProjectGoogleDocs` link metadata).
  3. Zero requests ever sent to `FakeChatService` even with a confirmed cloud summary provider configured, and strictly `GET /v1/documents/{id}?includeTabsContent=true` requests to Google Docs.
- Added Chromium and Firefox US2 browser journeys (`Trait("Task", "T009"); Trait("Category", "Browser")`) in `tests/LexScholar.Browser.Tests/GoogleDocsJourneyTests.fs` verifying confirmed unlink (preserving Google connection), live disconnect during a held read (`WaitUntilCancelled` + `Waiting`/`Cancelled` handshakes) deleting `google-docs-auth.json`, unconfirmed remote revocation Portuguese notice with safe `_blank`/`noopener` link to `https://myaccount.google.com/permissions`, zero disk persistence, zero secrets/doc text in DOM or `localStorage`/`sessionStorage`, and zero requests to `FakeChatService`.

## Verification

- Local build (`LexScholar.Server.Tests` + `LexScholar.Browser.Tests` with `-warnaserror`): **0 warnings, 0 errors**.
- Full dual-lane CI (`linux-x64` + `macos-arm64`, both Chromium and Firefox) executing all `Task=T009` contract and browser journeys on the `T009` PR (`build-and-test`).
