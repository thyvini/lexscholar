# Evidence: T010 — Documentation Reconciliation & Quickstart Validation (F007)

## Scope

- Reconciled user-facing workspace documentation in `docs/local-workspace.md` (`google-docs-auth.json` `0600`, metadata-only `ProjectGoogleDocs` in `workspace.sqlite`, self-configured Desktop OAuth client, 4-point Brazilian Portuguese scope disclosure, strictly in-memory multi-tab reading, confirmed unlink, and disconnect/revocation behavior).
- Updated `docs/specification-index.md` with F007 (`release/0.6.0`, pending release), `docs/agents/codebase.md` with all F007 modules/routes/patterns (`GoogleDocs.fs`, `GoogleDocsAccess.fs`, `ProjectGoogleDocs`, `ProjectGoogleDocRepository.fs`, `GoogleDocsAuthStore.fs`, `GoogleOAuthClient.fs`, `GoogleDocsClient.fs`, `GoogleDocsEndpoints.fs`, `GoogleHttpHandler`, client `GoogleDocs.fs`/`GoogleDocsApi`), and `AGENTS.md` active release branch pointer (`release/0.6.0`).
- Fixed relative links in `specs/007-readonly-google-docs/contracts/google-docs-api.md`.

## Dual-Lane CI Verification Matrix (`T001`–`T009`)

Every code/test slice passed dual-lane native `linux-x64` (`ubuntu-24.04`) and `macos-arm64` (`macos-15`) restore, `-warnaserror` build, candidate archive packaging, and the full test suite (all 5 test projects including Chromium and Firefox Playwright journeys, zero skips) plus `gpt-review` approval with no P0/P1 findings:

| Slice | PR | Dual-lane CI Run | Coverage |
|---|---|---|---|
| Planning (`spec`, `plan`, `research`, `data-model`, `contracts`, `quickstart`, `tasks`) | #245 | `48171599321` (docs fast-path) | Clarified requirements (`Q1=A`, `Q2=C`, `Q3=A`), `speckit-analyze` `must fix` items (`I1`, `I2`, `C1`, `C2`) applied |
| `T001` — Pure domain (`GoogleDocs.fs`) | #246 | `48173246457` | `GoogleOAuthClientRules`, RFC 7636 PKCE `S256`, `GoogleDocUrl.extractId`, read-only scope & refresh rules (37 unit tests) |
| `T002` — Application `Vault` (`GoogleDocsAccess.fs`) | #247 | `48175636429` | Single-lock vault, single-use 10-min `PendingAuth` (`FixedTimeEquals`), `ReadRun` cancellation, silent refresh & `invalid_grant` (12 unit tests) |
| `T003` — Storage (`ProjectGoogleDocs` migration + `0600` `GoogleDocsAuthStore`) | #248 | `48178694974` | Metadata-only SQLite table (`ON DELETE CASCADE`), atomic `0600` `google-docs-auth.json`, malformed-file cleanup |
| `T004` — HTTP adapters (`GoogleOAuthClient` + `GoogleDocsClient`) | #249 | `48183820817` | `AllowAutoRedirect = false`, 1 MB / 10 MB caps, 30s timeout, recursive `tabs`/`childTabs` + `body` parser, zero content/token logging |
| `T005` — Server routes (`GoogleDocsEndpoints.fs` + `FakeGoogleDocsService.fs`) | #251 | `48187721195` | `GoogleHttpHandler` DI isolation, `Cache-Control: no-store`, `context.Connection.LocalPort` redirect URI, Origin/CSRF, US1 contract tests |
| `T006` — Client Elmish (`GoogleDocs.fs` + `Texts.fs` + `FailureTexts.fs`) | #250 | `48187371766` | Pure Elmish state machine, 4-point FR-001 Portuguese scope disclosure, error mappings, fast Elmish tests |
| `T007` — UI wiring (`App.fs` + `app.css` + `Program.fs` query preservation) & US1 journeys | #252 | `48214490493` | Real Chromium & Firefox journeys: scope disclosure, OAuth client save + secret non-echo, denied/granted OAuth callback + URL stripping, local URL validation, multi-tab + nested child-tab read, reload/reopen, **Atualizar**, `invalid_grant` expiry recovery |
| `T008` — US2 unlink & disconnect/revoke flows | #253 | `48217622891` | Confirmed unlink preserving Google connection & other projects, held-read cancellation (`409 google_disconnected`), `google-docs-auth.json` deletion, confirmed vs. unconfirmed revocation reporting |
| `T009` — Zero-persistence, log/ZIP/storage hygiene & AI isolation | #254 | `48223319729` | Full 892-test suite (`linux-x64` 9m39s, `macos-arm64` 14m53s, 0 failed, 0 skipped): zero manuscript text/title on disk, zero secrets/text in HTTP responses, `CapturingProvider` logs, `localStorage`/`sessionStorage`, DOM, or `POST /api/library/export` ZIP, zero requests to `FakeChatService`, live held-read disconnect in Chromium & Firefox |

## Quickstart Scenario Mapping (`specs/007-readonly-google-docs/quickstart.md`)

1. **Configure Desktop OAuth Client, Read Scope Disclosure & Connect (SC-001, SC-002)**: Verified in `GoogleDocsContractTests` (`T005`, `T009`), `GoogleDocsStateTests` (`T006`), and `GoogleDocsJourneyTests` (`T007`, Chromium + Firefox).
2. **Link One Google Doc per Project & Read Multi-Tab Content In Memory (SC-001, SC-002, SC-003)**: Verified in `GoogleDocsDomainTests` (`T001`), `GoogleDocsClientsTests` (`T004`), `GoogleDocsContractTests` (`T005`, `T009`), and `GoogleDocsJourneyTests` (`T007`, Chromium + Firefox).
3. **Unlink, Disconnect & Revoke Hygiene (SC-004, SC-005)**: Verified in `GoogleDocsAccessTests` (`T002`), `GoogleDocsContractTests` (`T008`, `T009`), `GoogleDocsStateTests` (`T008`), and `GoogleDocsJourneyTests` (`T009`, Chromium + Firefox).

## Distinction Between Automated CI and Live Google Account Check

- All automated verification uses the deterministic in-process `FakeGoogleDocsService` (`oauth2.googleapis.com` and `docs.googleapis.com`) and Playwright route interception for `accounts.google.com` so zero real Google credentials or real manuscripts enter CI.
- End-to-end verification against a real private Google account and live Google Doc remains the owner-operated check documented in `docs/discovery/s001-google-docs.md`.
- This PR (`T010`) touches documentation/markdown files only and runs the docs fast-path CI (`build-and-test`) plus `gpt-review`.
