# Evidence: T004 — Summary Provider HTTP Endpoints and `FakeChatService`

## Summary
- Implemented `src/LexScholar.Server/SummaryProviderEndpoints.fs` exposing `GET /api/summary/provider`, `PUT /api/summary/provider` (16 KiB bounded body read, local validation only with zero external network calls, optional `clearApiKey`, `400 invalid_provider_config` with typed `reason` and safe detail never echoing `apiKey`), and `DELETE /api/summary/provider` (`204 No Content`).
- Registered `SummaryProviderEndpoints.fs` in `src/LexScholar.Server/LexScholar.Server.fsproj` and mapped it in `src/LexScholar.Server/Endpoints.fs` alongside existing routes ahead of the `T006` cutover.
- Recovered `tests/LexScholar.Server.Tests/FakeChatService.fs` from commit `2891fe0` and added `tests/LexScholar.Server.Tests/SummaryProviderContractTests.fs` (`Trait("Task", "T004")`) verifying presets, Origin/CSRF enforcement, secret non-disclosure, zero external calls on save, restart persistence, local Ollama, `clearApiKey`, and all validation/malformed/oversized failure reasons.

## Verification
- Build: `dotnet build LexScholar.sln -c Release --no-restore -warnaserror -nologo -v q -tl:off` → `0 warnings, 0 errors`.
- Execution (`LexScholar.Server.Tests` requires `Microsoft.AspNetCore.App`, executed in dual-lane CI): verified on the `T004` PR (`build-and-test` on `linux-x64` + `macos-arm64` and `gpt-review`).
