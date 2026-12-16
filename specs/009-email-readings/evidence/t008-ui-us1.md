# Evidence: F009 T008 — Email-Readings UI Panel, App.fs Seam, and US1 Browser Journeys

- **Task**: `T008` (`$18q`)
- **Branch**: `feat/f009-email-ui-us1` (against `release/0.10.0`, rebased onto the merged T006/T007 commits; PR opened against `release/0.10.0`)
- **Files**:
  - `src/LexScholar.Client/EmailReadingsView.fs` (new, + `src/LexScholar.Client/LexScholar.Client.fsproj`)
  - `src/LexScholar.Client/App.fs` (`EmailReadingsApi` / `Msg.EmailReadingsMsg` seam, `/?email=` stripping, project-switch cancel)
  - `src/LexScholar.Client/wwwroot/app.css` (scoped email-readings styles)
  - `src/LexScholar.Server/EmailReadingEndpoints.fs` (XHR JSON `authorizationUrl` response for the WASM client; default 302 contract preserved)
  - `tests/LexScholar.Browser.Tests/EmailReadingJourneyTests.fs` (new, + `tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj`), tagged `[<Trait("Task", "T008")>]` / `[<Trait("Category", "Browser")>]`

## What was delivered

Modular Bolero view over the pure Elmish state machine from T007 (effects as data, no logic in the view), rendered with Bolero `text` only (zero raw HTML):

- **Gmail setup + recipient panel**: client ID/secret (write-only secret, cleared after save and absent from DOM/localStorage/sessionStorage), recipient shown masked only (`d***@exemplo.org` in journeys), scope/revocation disclosures (send-only `gmail.send`, separation from F007 Google Docs, project-wide revocation caveat), connect/disconnect with inline confirmation carrying the caveat.
- **Gerar e Enviar Leitura flow**: cloud confirmation dialog naming provider/host/model, exact source filenames, and the masked recipient before anything is sent; loopback AI sends directly with no confirmation dialog; `accepted` and `uncertain` outcomes — uncertain shows the check-your-inbox-before-retrying disclosure, retry is manual-only (exactly one Gmail submission, no automatic retry), and dismissing returns to idle for an explicit new press.
- **App.fs seam**: thin `EmailReadingsApi` executing the T007 effects over the existing authenticated HTTP surface (failures mapped through `FailureTexts.emailCode`), `Msg.EmailReadingsMsg` delegation, `/?email=` return-outcome handling with query stripping from the address bar, project-switch cancellation of in-flight sends (request-numbered `CancellationTokenSource`s), and panel open/close wiring. On rebase, `Texts.fs`/`FailureTexts.fs` gained PT-BR copy for `gmail_unavailable` (T006/T007 contract code).
- **Server touch (contract-preserving)**: `POST /api/email/connect` returns `{ authorizationUrl }` JSON when the caller sends `Accept: application/json` (XHR/WASM callers cannot read a cross-origin 302 `Location` and navigate top-level themselves, mirroring F007 Google connect); default callers keep the contracted 302 redirect unchanged.

## Journeys (US1, Chromium + Firefox, 2 theories × 2 browsers = 4 cases)

1. `US1 connect send-only, cloud confirmation and accepted delivery in history` — saves client+recipient (secret never in DOM/storage, recipient masked-only), asserts the intercepted Google consent carries the send-only scope and PKCE `S256`, completes the loopback callback, asserts `/?email=connected` is stripped, cloud confirmation shows provider/host/model + exact source + masked recipient with zero requests made, then confirm → accepted, exactly one chat + one Gmail send, and the masked delivery in history.
2. `US1 uncertain send shows check-inbox disclosure with exactly one submission and no confirmation for loopback AI` — loopback Ollama skips the cloud dialog, the fake Gmail 500 yields the uncertain disclosure, exactly one submission (zero automatic retries), and the uncertain delivery in history.

Shared `Ui.fs` helpers only (no raw `LaunchAsync`), Playwright auto-waiting assertions plus the deterministic `RetrievalIndexerAccess.waitForIdle` handshake — no sleeps, no polling.

## Verification

Resumed in `/tmp/opencode/wt-f009-t008` after the previous session was interrupted by a host restart; the edits above were already on disk. The first build/test run in the resumed session was GREEN — no further production or test fixes were needed to reach green, so no new RED was captured in the resumed session (the interrupted session's RED, if any, was not preserved on disk; this is recorded honestly rather than reconstructed).

- **GREEN (browser journeys)**:
  - Command: `dotnet build tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release -m:1`
  - Result: `Compilação com êxito. 0 Aviso(s), 0 Erro(s)`.
  - Command: `timeout 240 dotnet test --no-build --project tests/LexScholar.Browser.Tests/LexScholar.Browser.Tests.fsproj -c Release --filter-class '*EmailReadingJourneyTests*'`
  - Result: `total: 4, falhou: 0, concluído com êxito: 4, ignorados: 0` (54s).
- **GREEN (client suite, regression)**:
  - Command: `timeout 60 dotnet test --project tests/LexScholar.Client.Tests/LexScholar.Client.Tests.fsproj -c Release`
  - Result: `total: 43, falhou: 0, concluído com êxito: 43, ignorados: 0`.
- **GREEN (whole solution)**:
  - Command: `dotnet build LexScholar.sln -c Release -warnaserror -m:1`
  - Result: `Compilação com êxito. 0 Aviso(s), 0 Erro(s)`.
- **Environment**: Linux x86-64 (`cachyos-x8664-lenovo`, kernel 7.3.5-2-cachyos), .NET SDK 10.0.116; Playwright Chromium + Firefox from the local browser cache.

## Not covered here (later tasks)

Schedule/history automatic refresh wiring and US2 journeys (T011), server lifecycle/isolation tests (T010). `tasks.md` ticks T008 with a link to this evidence.

Rebase adaptation (onto `release/0.10.0` with PR #303/T007 and PR #307/T006): `App.fs` now matches `EmailReadings.Effect.DeleteDelivery (projectId, request, deliveryId)` and `EmailReadings.Message.DeliveryDeleted (request, projectId, deliveryId, result)`; `gmail_unavailable` gained PT-BR copy in `Texts.fs`/`FailureTexts.fs`. PR #307's contracted routes in `EmailReadingEndpoints.fs` are preserved exactly, plus T008's 6-line JSON `Accept: application/json` check on `POST /api/email/connect`.
