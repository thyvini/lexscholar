# Quickstart & Validation Guide: Self-Contained Email Readings (F009)

**Feature**: `009-email-readings` | **Target Release**: `v0.10.0` (`release/0.10.0`)

## Prerequisites

- Local workspace running on `127.0.0.1:<port>` (`dotnet run --project src/LexScholar.Server`).
- A research project with at least one associated PDF that has a saved summary (or readable text; image-only PDFs are disclosed as unreadable — no OCR).
- An AI provider configured via **Serviço de resumo** (F013). Use a cloud preset to verify confirmations, a loopback/Ollama endpoint to verify confirmation-skipping.
- Your own Google Cloud project with the Gmail API enabled and a Desktop OAuth client (Client ID/Secret), plus the recipient address that should receive readings. Recommended (S003 caveat): a **separate** Google Cloud project for the email client, because Google revocation is project-wide. No real account, credentials, or message are exercised by automated tests — CI uses deterministic fakes; the live send below is an owner-operated check.

## Validation Walkthrough

1. **Configure Gmail send-only + recipient (US1)**:
   - Open the email-readings setup and read the Portuguese disclosure: send-only (`gmail.send`) permission, no mailbox reading, separation from Google Docs (F007), and the project-wide revocation caveat.
   - Save your Desktop Client ID/Secret and the explicit recipient address; verify the status shows the client connected state with the recipient **masked** only, and that the secret is never echoed back.
   - Connect via the system browser consent; deny once and verify `/?email=denied` with no tokens saved and nothing sent, then approve and verify `/?email=connected`.
2. **Send on demand with cloud confirmation (US1)**:
   - With a cloud AI provider, choose **Gerar e Enviar Leitura**. Verify the confirmation names provider, host, model, the exact source filenames, and the masked recipient. Cancel once (no AI/email call, view preserved), then confirm.
   - Verify exactly one email arrives: plain-text and mobile HTML alternatives both readable, reading in Brazilian Portuguese at ~10–15 minutes, AI-assistance notice and source list present, accented text intact, and markup in filenames/reading rendered as literal text (no injected HTML).
   - Verify delivery history shows `accepted`, timestamp, trigger `manual`, masked recipient, source count, AI provenance, and the Gmail message ID — with the notice that acceptance is not inbox-delivery proof.
3. **Uncertain-send safety (US1, automated fake)**:
   - In the task test suite, simulate a timeout/ambiguous 5xx after submission: verify exactly **one** Gmail submission attempt, one delivery recorded `uncertain`, zero automatic retries, and the explicit check-your-inbox-before-retrying disclosure. Verify an explicit researcher retry creates a new attempt/delivery.
4. **Daily schedule: recurring consent + skip-missed-days (US2)**:
   - Enable the daily schedule with a cloud provider without recurring opt-in: verify refusal with a provider/host/model recurring-confirmation preview. Re-enable with explicit opt-in; verify the consent snapshot is stored.
   - With the host off across days, restart: verify **no backlog burst** (no sends for missed days) and at most one current-day send. In automated tests, advance the injected clock and verify one fire per local date, no same-day duplicate on repeated ticks/restart, and no fire when the provider changed since consent (loopback AI skips the recurring prompt entirely).
   - Edit the time/timezone, disable, and delete the schedule; verify past deliveries are unchanged and no backlog is created.
5. **History, disconnect, and isolation (US2)**:
   - Inspect deliveries, delete one entry (explicit only), and verify other entries/projects are untouched. Remove a project at the storage level and verify its schedule/deliveries cascade.
   - Disconnect Gmail after reading the revocation caveat: verify local credentials are deleted, schedules disabled, an in-flight send cancels, best-effort revocation is requested, and (when revocation cannot be confirmed) the Portuguese manual-revocation guidance appears. Reconnecting requires saving the client again.
   - Verify tri-handler isolation in tests: email sends hit only the email fake, Google Docs reads only the Google fake (F009 never touches the F007 vault), AI composition only the summary fake. Export the library ZIP and verify **no** `email-reading-auth.json`, schedules, deliveries, recipient, reading text, or email body appear in it.
6. **Verify Automated Suite**:
   - Task-scoped checks: `scripts/check.sh T001 T002 T003 T004 T005 T006 T007 T008 T009 T010 T011`
   - Dual-lane CI (`linux-x64` + `macos-arm64`) full suite green with zero skips, including Chromium + Firefox journeys.
