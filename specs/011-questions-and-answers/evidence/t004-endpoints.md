# Evidence: F011 T004 — Grounded Q&A HTTP Endpoints & Contract Security Tests

- **Task**: `T004` (`$185`)
- **Branch**: `feat/f011-qa-endpoints` (against `release/0.9.0`)
- **Files**:
  - `src/LexScholar.Server/QuestionsEndpoints.fs` (+ `src/LexScholar.Server/Endpoints.fs`, `src/LexScholar.Server/LexScholar.Server.fsproj`)
  - `tests/LexScholar.Server.Tests/QuestionsContractTests.fs` (+ `tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj`)

## Verification

- **RED**: Wrote `QuestionsContractTests.fs` tagged `[<Trait("Task", "T004")>]` before mapping `/api/questions/*` routes; tests failed as expected.
- **GREEN**:
  - Command: `PATH=/tmp/opencode/dotnet:$PATH dotnet test --project tests/LexScholar.Server.Tests/LexScholar.Server.Tests.fsproj -c Release --filter-class '*QuestionsContractTests*'`
  - Result: `total: 9, falhou: 0, concluído com êxito: 9, ignorados: 0` (9.8s, 0 build warnings/errors).
  - Covers: CSRF/Origin/Host security on `POST /api/questions/ask` and `DELETE /api/questions/{id}`, `Cache-Control: no-store` on all routes, 16 KiB body cap (`413`), invalid scope/question (`400`), unknown project/document (`404`), `200 no_evidence` short-circuit (0 outbound AI calls, 0 persisted rows), `503 summary_not_configured`, cloud `409 confirmation_required` with exact `passages` preview, cloud `confirmSend=true` rejecting missing/mismatched `approvedPassages` with fresh `409`, cloud `confirmSend=true` with matching `approvedPassages` returning `201` + `GET`/`DELETE` lifecycle, local loopback auto-proceed with `confirmSend=false`, `429 rate_limited`, `502 qa_unusable_response`, and `409 provider_changed` when provider is removed mid-flight.
- **CI**: Verified on PR against `release/0.9.0` (`linux-x64` + `macos-arm64` full suite + `gpt-review`).
