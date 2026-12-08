# Quickstart Validation Guide: F007 — Read-Only Google Docs

**Feature**: [spec.md](spec.md) · **Contract**: [google-docs-api.md](contracts/google-docs-api.md) · **Data Model**: [data-model.md](data-model.md)

## Prerequisites

- .NET SDK pinned in `global.json`
- Playwright browsers installed (`scripts/install-browsers.sh`) for real-browser journeys
- For automated verification: no real Google account is needed (`FakeGoogleDocsService` stands in for `oauth2.googleapis.com` and `docs.googleapis.com`).
- For optional live verification against a real private Google Doc: follow the owner-operated Google Cloud Desktop OAuth setup in [s001-google-docs.md](../../docs/discovery/s001-google-docs.md).

## Automated Verification

```sh
scripts/check.sh T001 T002 ...   # targeted slices during development
dotnet build LexScholar.sln -c Release --no-restore -warnaserror
dotnet test --solution LexScholar.sln --configuration Release
```

## End-to-End Researcher Validation Scenarios

### 1. Configure Desktop OAuth Client, Read Scope Disclosure & Connect (SC-001, SC-002)
1. Start LexScholar on a clean workspace (`http://127.0.0.1:5000`) and create/select a research project.
2. Open **Google Docs** in the top bar.
3. Verify the Brazilian Portuguese disclosure explicitly explains: (a) Google's read-only permission covers all Docs readable by the account, (b) LexScholar only requests explicitly pasted links, (c) zero edits or Drive listing, and (d) zero automatic sending to AI summary providers.
4. Save a Desktop OAuth `ClientId` and `ClientSecret`, reload, and verify `ClientSecret` is never echoed in the UI, `GET /api/google/connection`, or browser storage.
5. Click **Conectar Google**, verify denied consent leaves the workspace disconnected with a Portuguese notice, then complete consent and verify the connected state appears.

### 2. Link One Google Doc per Project & Read Multi-Tab Content In Memory (SC-001, SC-002, SC-003)
1. Paste an invalid or non-Docs link (e.g., Google Sheets or arbitrary URL) into the project's **Manuscrito** form and verify it is rejected locally with a Portuguese error.
2. Paste a valid Google Docs URL (`https://docs.google.com/document/d/<id>/edit?usp=sharing`), save, and open the linked **Manuscrito**.
3. Verify LexScholar fetches ONLY `GET /v1/documents/<id>?includeTabsContent=true` (zero Drive list, zero writes, zero calls to any AI summary provider) and displays the document title, top-level tabs, nested child tabs, headings/paragraphs/lists/tables, last-read timestamp, and a safe new-tab **Abrir no Google Docs** link.
4. Confirm zero manuscript text is persisted in `workspace.sqlite` or the data directory.
5. Edit the upstream document (in fake/live Google Docs), click **Atualizar**, and verify updated content appears (including transparent token refresh when near expiry).
6. Simulate `invalid_grant` expiration and verify LexScholar clears stale tokens, preserves the project link and OAuth client config, and prompts reconnection in Portuguese.

### 3. Unlink, Disconnect & Revoke Hygiene (SC-004, SC-005)
1. Click **Desvincular** on the project's linked Doc, confirm, and verify the link disappears while the Google connection stays active.
2. Re-link a Doc, start a read held in flight, then click **Desconectar Google**: verify the active read cancels (`google_disconnected`), `google-docs-auth.json` is deleted from disk, Google revocation is called, and an unreachable revocation endpoint displays the Portuguese manual-revocation warning while still deleting local credentials.
3. Export the library ZIP (`POST /api/library/export`) and verify zero Google tokens, OAuth secrets, or Google Doc text appear in the ZIP, host logs, or browser storage.
