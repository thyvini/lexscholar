# Evidence: T005 — Google Docs Server Endpoints, FakeGoogleDocsService & US1 Contract Tests

## Scope

- Implemented `src/LexScholar.Server/GoogleDocsEndpoints.fs` (`GoogleHttpHandler` DI wrapper distinct from F013's summary `HttpMessageHandler`, `Cache-Control: no-store` on all `/api/google/*` and `/api/projects/{projectId}/google-doc*` responses, `redirect_uri` derived from `context.Connection.LocalPort`, `GET /api/google/connection`, `PUT /api/google/client` with 16 KiB body cap, `POST /api/google/connect`, `GET /api/google/callback` redirecting to `/?google=connected|denied|failed`, `DELETE /api/google/connection`, `GET`/`PUT` (4 KiB body cap)/`DELETE /api/projects/{projectId:guid}/google-doc`, and `POST /api/projects/{projectId:guid}/google-doc/read`), registered in `LexScholar.Server.fsproj` and mapped in `Endpoints.fs`.
- Added optional `?googleHandler: HttpMessageHandler` parameter to `TestHarness.Start` in `tests/LexScholar.Server.Tests/TestHarness.fs`.
- Implemented `tests/LexScholar.Server.Tests/FakeGoogleDocsService.fs` routing `oauth2.googleapis.com` (`/token`, `/revoke`) and `docs.googleapis.com` (`/v1/documents/{id}`) with `Reply | Status | WaitUntilCancelled | Hold` and `Waiting`/`Cancelled`/`Release()` handshakes.
- Added US1 HTTP contract tests (`Trait("Task", "T005")`) in `tests/LexScholar.Server.Tests/GoogleDocsContractTests.fs`.

## Verification

- Local build (`dotnet build tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-restore -warnaserror -nologo -v m -nr:false`): **0 warnings, 0 errors**.
- Note: Local host lacks `Microsoft.AspNetCore.App` shared runtime; full `LexScholar.Server.Tests` (`Task=T005` + full suite) executes in dual-lane CI (`linux-x64` + `macos-arm64`) on the `T005` PR (`build-and-test`).
