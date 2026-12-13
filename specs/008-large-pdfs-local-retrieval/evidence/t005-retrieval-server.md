# Verification Evidence — F008 T005 (Server Retrieval Endpoints, Backfill & Import/Deletion Wiring)

- **Branch**: `feat/f008-retrieval-server`
- **Scope**: `src/LexScholar.Server/RetrievalEndpoints.fs`, `src/LexScholar.Server/LexScholar.Server.fsproj`, `src/LexScholar.Server/Endpoints.fs`, `src/LexScholar.Server/LibraryEndpoints.fs`, `src/LexScholar.Server/LibraryDeletionEndpoints.fs`, `tests/LexScholar.Server.Tests/TestHarness.fs`, `tests/LexScholar.Server.Tests/RetrievalContractTests.fs`, `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`.

## GREEN

Command (SDK 10.0.116, which ships the `Microsoft.AspNetCore.App` shared framework):
```sh
dotnet build tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release -warnaserror
XDG_DATA_HOME=/tmp/xdg dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --no-build --filter-trait 'Task=T005'
```

Result:
- Build: 0 warnings, 0 errors.
- `Aprovado! total: 38, falhou: 0, ignorados: 0` (11 s).

Full non-browser solution suite on the same commit:
```sh
dotnet test --solution LexScholar.sln -c Release --no-build --filter-not-trait 'Category=Browser'
```
- `Aprovado! total: 850, falhou: 0, ignorados: 0` (1 m 08 s).

## Notes

- The first run of the new contract test failed on one assertion: it expected
  `400` for a `POST /api/retrieval/reindex` without a CSRF token, while
  `HostSecurity` returns `403 invalid_antiforgery_token` (as
  `HostSecurityTests` and `GoogleDocsContractTests` already assert). The test
  now expects `403`; the endpoint itself was unaffected.
- This branch is stacked on `feat/f008-retrieval-infra` (T004) and was merged
  with the T004 review fixes before opening the PR.

## Sensitivity check

`RetrievalEndpoints.maxReindexBodyBytes` was raised from `4096` to `8192`
(production code, uncommitted) and the T005 suite was rerun: `total: 38,
falhou: 1` — the oversized-body assertion returned `200`/accepted the payload
instead of `413 body_too_large`. The constant was restored and the suite
returned to 38/38, confirming the test observes the real body cap rather than
merely exercising success paths.

## Review round 1 (PR #265, `gpt-review · muse-ember-1.1-free`)

- **P2 (accepted risk)** — `GET /api/retrieval/status` save-path page-count
  validation is not defended separately; the index row's `PageCount` comes from
  the document record written by the upload path, and this endpoint only reads
  it. No new write surface.
- **P2 (accepted risk)** — `readSelected` error mapping funnels every
  extraction failure to `DocumentUnavailable`; the search path never surfaces
  which page failed, by design, so the client cannot depend on a finer code.
- **P2 (deferred)** — stale `IndexVersion` rows are unreachable while the
  schema `CHECK (IndexVersion >= 1)` and `currentIndexVersion = 1` hold; F011
  bumps the constant and must add that coverage then.
