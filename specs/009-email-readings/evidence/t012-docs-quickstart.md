# Evidence: F009 T012 — Documentation Reconciliation and Quickstart Map

- **Task**: `T012` (`$18v`)
- **Branch**: `docs/f009-reconciliation` (against `release/0.10.0`)
- **Reconciled documentation**: `docs/agents/codebase.md` (F009 module map and test seams); `docs/local-workspace.md` (researcher setup, consent, scheduling, uncertain sends, export); `docs/specification-index.md`; `docs/product/vision-roadmap.md`; `AGENTS.md` active release pointer.
- **Quickstart**: [`quickstart.md`](../quickstart.md); implementation evidence is recorded in `t001-domain.md` through `t011-client-us2.md` (the individual task evidence files).

## Quickstart Verification Map

| Quickstart step | Automated evidence and PRs on `release/0.10.0` |
| --- | --- |
| 1. Configure Desktop OAuth client, masked recipient, send-only consent and callback | T001–T004: domain rules, isolated OAuth vault, `0600` auth store, Gmail OAuth client — PRs #300–#305. T006: callback/contract/security behavior — PR #307. |
| 2. Compose and send, cloud AI confirmation, MIME alternatives and accepted history | T001/T004: pure MIME construction and Gmail response mapping — PRs #300/#305. T005: source selection, consent and delivery workflow — PR #306. T007/T008: client state, confirmation and Chromium/Firefox journey — PRs #303/#309. |
| 3. Ambiguous/uncertain send, exactly one submission, explicit retry only | T001/T004: closed outcome classifier and single-submit client — PRs #300/#305. T005/T006: persistence and HTTP mapping — PRs #306/#307. T008/T010/T011: UI disclosure, isolation and explicit retry behavior — PRs #309–#311. |
| 4. Daily schedule, recurring consent, timezone and skip-missed-days | T005: pure due decision and claim-before-fire workflow — PR #306. T009: hosted scheduler, injectable `EmailClock`, no-backlog and once-per-date tests — PR #308. T010/T011: lifecycle/export and client schedule/history journeys — PRs #310/#311. |
| 5. History, disconnect, isolation and export exclusion | T003/T005/T006: metadata persistence, workflows and contract — PRs #304/#306/#307. T010: tri-handler isolation, cleanup/cascade and archive exclusion — PR #310. T011: client history/disconnect journeys — PR #311. |
| 6. Automated validation | Task-scoped checks and browser journeys are recorded in T001–T011 evidence. Dual-lane `linux-x64` and `macos-arm64` full-suite CI passed with zero skips on the implementation PRs #300–#311; the Markdown-only reconciliation uses the documentation fast path, with no code verification applicable. |

The live Gmail consent and send in quickstart steps 1–2 are owner-operated checks. Automated tests use deterministic fakes and do not access a real Google account, mailbox, credential, or message.

## Accepted Risks and Review Notes

- Google revocation can affect all OAuth scopes in a Google Cloud project. This is disclosed to researchers; using a separate project for the email client is recommended, not enforced (research R1).
- An uncertain delivery cannot be reconciled with `gmail.send` alone. The delivery remains terminal and the user must check the inbox before explicitly retrying (research R4).
- Non-blocking P2 review notes from the T002/T006 PR reviews are accepted as recorded in [`t002-vault.md`](t002-vault.md) and [`t006-http-api.md`](t006-http-api.md); the associated P1 findings were fixed in those PRs. They do not block the documented release verification.

T012 changes Markdown only. No source, project, build, test, or other configuration files were changed.
