# Feature Specification: Read-Only Google Docs

**Feature Branch**: `007-readonly-google-docs`

**Created**: 2026-12-08

**Status**: Clarified (Ready for Planning)

**Input**: User description: "F007 — Read-only Google Docs: read-only access to an explicitly linked private Google Doc from a LexScholar research project, grounded in S001 ($16g) discovery findings."

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Connect Google read-only and read a linked Google Doc in a project (Priority: P1)

As a single researcher working on a project in LexScholar, I want to authorize read-only Google Docs access after seeing a clear Portuguese explanation of the permission scope, paste the link to a private Google Doc inside my research project, and read its full content (including all tabs and nested child tabs) inside LexScholar without leaving the workspace or risking accidental edits to my manuscript.

**Why this priority**: Linking and reading a private research manuscript alongside project sources is the core value of F007. Without explicit consent, strict read-only access, and full multi-tab reading, the researcher cannot use their live Google Docs draft inside LexScholar.

**Independent Test**: On a workspace with a research project, complete the read-only Google authorization flow after reading the Portuguese scope disclosure, paste a private Google Doc URL, verify LexScholar extracts only the document identifier locally and displays the document title, tab hierarchy (top-level and nested child tabs), and text read-only, refresh to pick up a subsequent revision in Google Docs, and verify no edits or Drive listings are ever requested.

**Acceptance Scenarios**:

1. **Given** the researcher has not authorized Google access yet, **When** they open the Google Docs connection control, **Then** LexScholar explains clearly in Brazilian Portuguese before starting consent that Google's read-only Docs permission technically covers all Google Docs readable by the account, that LexScholar will only ever request documents whose links the researcher explicitly pastes, and that LexScholar never edits documents, lists Drive files, or sends manuscript text to any AI summary service.
2. **Given** the researcher denies consent or cancels authorization, **When** they return to LexScholar, **Then** no credentials are saved, no document is fetched, and a clear Portuguese message confirms nothing was connected.
3. **Given** the researcher authorizes read-only Google Docs access and pastes a valid Google Docs link into the active project, **When** they link the document, **Then** LexScholar extracts the document identifier locally, saves only the project's link reference, fetches that document read-only on demand including all top-level and nested child tabs, and displays its title, tab structure, readable text, and last-read timestamp strictly read-only alongside a link to open the original Google Doc in a new browser tab.
4. **Given** a linked Google Doc has been edited externally in Google Docs, **When** the researcher clicks **Atualizar** (Refresh) (or reopens the linked manuscript), **Then** LexScholar fetches the latest read-only content live in memory (using silent session renewal when needed, without re-prompting while the grant remains valid) and updates the displayed text and last-read timestamp without persisting manuscript text to disk.
5. **Given** the researcher pastes a malformed URL, a non-Google-Docs link, or a link to a document the authorized account cannot read (or that no longer exists), **When** LexScholar attempts to link or refresh it, **Then** LexScholar shows an actionable Portuguese error message without losing any previously linked state or exposing raw provider error details.
6. **Given** the Google authorization expires or is revoked externally (for example after the 7-day Testing window or via Google account settings), **When** the researcher attempts to link or refresh a document, **Then** LexScholar detects that authorization ended, clears stale local credentials, keeps the project's link record intact, and prompts the researcher in Portuguese to reconnect.

---

### User Story 2 - Unlink a Google Doc or disconnect and revoke Google access (Priority: P2)

As a researcher protecting sensitive manuscripts, I want to unlink a Google Doc from a project or disconnect my Google account completely so that local credentials and any local document copy are removed and LexScholar asks Google to revoke its access grant.

**Why this priority**: Constitution Principle II requires meaningful local and remote control over connected accounts and research material, including clear revocation disclosure when external revocation cannot be confirmed.

**Independent Test**: Link and read a Google Doc in a project, unlink it to verify the project link and any local copy are removed while the Google connection remains usable for other projects; then disconnect Google access and verify local credentials are deleted immediately, Google revocation is requested, and if revocation cannot be confirmed the researcher is warned in Portuguese and directed to Google account permissions.

**Acceptance Scenarios**:

1. **Given** a project has a linked Google Doc, **When** the researcher clicks **Desvincular** (Unlink) and confirms, **Then** LexScholar removes the project's link record and clears any in-memory view without modifying the original Google Doc and without disconnecting the Google account.
2. **Given** the researcher has an active Google connection, **When** they choose **Desconectar Google**, **Then** LexScholar explains that revoking access removes this app's grant for that Google account, cancels any in-flight Google Docs read, deletes local Google credentials immediately, and submits a best-effort revocation request to Google.
3. **Given** Google's revocation endpoint is unreachable or does not confirm revocation during disconnect, **When** disconnect completes, **Then** local credentials are still deleted, no further Google Docs reads occur, and LexScholar informs the researcher in Portuguese that local credentials were removed while recommending manual disconnection in Google account permissions.
4. **Given** a project has a linked Google Doc and the researcher deletes local credentials by disconnecting, **When** they inspect the workspace afterward, **Then** zero Google tokens or document text remain in browser storage, HTTP responses, or host logs.

---

### Edge Cases

- **Multi-tab documents with empty or deeply nested tabs**: Documents with multiple top-level tabs, nested child tabs, or tabs containing only tables/headings/images must render in document order without crashing, clearly indicating when a tab has no readable text.
- **Unreachable Google services or timeouts**: Network failures, timeouts, or temporary Google service errors during a read or refresh must fail cleanly with a Portuguese message while leaving the project's link record intact and never hanging the workspace.
- **URL variations**: Links with query parameters (`?usp=sharing`, `?tab=t.0`), fragments (`#heading=...`), or `/u/0/` account prefixes around `/document/d/{id}` must extract the exact document ID locally without following redirects or fetching arbitrary URLs.
- **Non-native Drive files**: Links to Google Sheets, Slides, Drive folders, or uploaded PDFs/DOCX files on Drive (which do not match native Google Docs URLs or return unsupported-document errors) must be rejected with a clear Portuguese explanation that only native Google Docs are supported.
- **Cross-site & loopback security**: All state-changing link, refresh, unlink, connect, and disconnect operations must enforce loopback-only access, Host/Origin validation, and antiforgery protection; OAuth callbacks must validate fresh single-use state and authorization proof and never log tokens, authorization codes, or document text.
- **Strict isolation from AI summary providers**: Reading or refreshing a linked Google Doc MUST NEVER automatically send manuscript text to any configured summary provider (F013) or external service.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST allow a researcher to authorize read-only access to Google Docs through an explicit consent flow preceded by a Brazilian Portuguese disclosure explaining: (a) Google's read-only Docs permission covers all Google Docs readable by the account, (b) LexScholar only requests documents whose links the researcher explicitly pastes, (c) LexScholar never edits Google Docs or lists Google Drive files, and (d) reading a Google Doc never sends its text to any AI summary service.
- **FR-002**: System MUST support linking at most one Google Doc manuscript ("Manuscrito do projeto") per research project by pasting a Google Docs URL and extracting the document identifier locally, with the ability to replace or unlink that project's link.
- **FR-003**: System MUST fetch the linked Google Doc strictly read-only for the exact linked document identifier only, reading every top-level tab and nested child tab in order, and MUST NOT request write scopes, Drive listing/search scopes, or follow links inside the document body.
- **FR-004**: System MUST fetch Google Doc content strictly in memory on demand and MUST NOT persist Google Doc text, tab bodies, or document snapshots to disk (storing only the project's link identifier metadata locally, which is excluded from library ZIP exports alongside credentials).
- **FR-005**: System MUST allow the researcher to configure their own Google Cloud Desktop OAuth Client ID and Client Secret locally in-app before initiating Google authorization, storing those credentials owner-only on disk without ever echoing the client secret back in API responses, UI fields, host logs, or browser storage.
- **FR-006**: System MUST provide an explicit Portuguese **Atualizar** action to re-read the linked Google Doc from Google Docs, renewing expired access tokens transparently while the authorization remains valid and prompting for fresh reconnection with stale credentials cleared if renewal is rejected.
- **FR-007**: System MUST render linked Google Doc content strictly read-only in Brazilian Portuguese UI, preserving tab hierarchy and readable paragraphs/headings/lists/tables, showing document title and last-read timestamp, and providing a safe new-tab link to open the original document in Google Docs.
- **FR-008**: System MUST allow the researcher to unlink the project's Google Doc with confirmation, removing the project's link record and clearing any in-memory view without altering the original Google Doc or disconnecting the Google account.
- **FR-009**: System MUST allow the researcher to disconnect their Google account, cancelling any active Google Docs read, deleting locally stored Google credentials immediately, sending a best-effort revocation request to Google, and clearly informing the researcher in Portuguese if remote revocation could not be confirmed.
- **FR-010**: System MUST store any local Google credentials with owner-only filesystem permissions, MUST exclude Google credentials from library ZIP exports, and MUST never expose tokens, OAuth secrets, authorization codes, or document text in API error responses, host logs, or browser storage.
- **FR-011**: System MUST validate pasted Google Docs links locally before making external calls, rejecting non-Google-Docs links and malformed identifiers with clear Portuguese messages, and MUST surface distinct Portuguese errors for missing permissions, missing documents, rate limits, expired authorization, and unreachable Google services.
- **FR-012**: System MUST keep linked Google Docs completely separate from AI summary generation: linking, opening, or refreshing a Google Doc MUST NOT send its text to any configured summary provider.

### Key Entities *(include if feature involves data)*

- **Google Connection**: Represents the workspace's optional self-configured Google Cloud Desktop OAuth client (client ID, owner-only client secret) and read-only Google Docs authorization state (connected/disconnected, token expiry metadata — secrets and tokens never exposed to the browser or exports).
- **Linked Google Doc**: Associates at most one explicitly pasted Google Doc identifier with a research project (project reference, canonical document ID, canonical Google Docs URL, linked timestamp). Document title and tab content are fetched live in memory on demand and never persisted to disk.
- **Document Tab**: A transient, in-memory node in a fetched Google Doc's tab hierarchy (tab ID, title, readable text blocks, ordered child tabs).

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: On a local workspace, the researcher can read the Portuguese scope disclosure, complete read-only Google authorization, paste a Google Docs link into a project, and view all top-level and nested child tabs read-only in under 2 minutes.
- **SC-002**: 100% of automated contract and browser verification checks confirm that LexScholar requests only the explicitly linked document ID(s) with read-only scope, issues zero write or Drive-list requests, and sends zero manuscript text to any AI summary provider.
- **SC-003**: Refreshing a linked document reflects upstream edits across all tabs on the first explicit refresh without re-prompting for consent while authorization is valid, and cleanly prompts reconnection when authorization has expired or been revoked.
- **SC-004**: Unlinking a document removes its project link record immediately, zero Google Doc text is ever persisted to disk, and disconnecting Google removes 100% of local Google token/OAuth state as requested, triggers remote revocation, and leaves zero tokens, secrets, or document text in application responses, host logs, browser storage, or library ZIP exports.
- **SC-005**: All user flows work consistently in both Chromium and Firefox on Linux (x86-64) and macOS (ARM64) with Brazilian Portuguese UI copy and actionable error messages.

## Assumptions

- **Single researcher, local workspace**: LexScholar remains a local single-researcher app on Linux (x86-64) and macOS (ARM64) with Firefox and Chromium; multi-user collaboration, cloud sync, and mobile clients are out of scope.
- **No AI sending in F007**: Sending Google Doc text to an AI summary or feedback service is explicitly out of scope for F007 and requires a separate future specification and opt-in (Constitution Principle II & V).
- **No editing or Drive browsing**: F007 never edits Google Docs, creates comments/suggestions, or browses/searches Google Drive.
- **Live Google verification**: Automated CI verifies all OAuth/Docs flows against deterministic local fake Google OAuth/Docs handlers; end-to-end verification against a real private Google account/Doc (the open S001 owner experiment in `docs/discovery/s001-google-docs.md`) remains an owner-operated check outside CI.
- **Size budget**: Scoped to two tightly focused user stories (P1 connect/link/read/refresh; P2 unlink/disconnect/revoke) targeting ~10–14 vertical-slice tasks so F007 ships as a clean, reviewable increment (`release/0.6.0`).
