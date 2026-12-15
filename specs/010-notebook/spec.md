# Feature Specification: Project Notebook

**Feature Branch**: `010-notebook`

**Created**: 2026-12-09

**Status**: Approved Scope (Ready for Planning)

**Input**: Owner-approved scope (A3, 2026-12-09): "F010 — Notebook: local notes per research project with clickable PDF page citations, plain-text / Markdown-friendly safe rendering, CRUD per project with confirmed deletion, Brazilian Portuguese UI, included in library export archives with structured metadata and readable text files, and clean handling on project or document deletion."

## User Scenarios & Testing *(mandatory)*

### User Story 1 - Create, read, edit, and delete project notes with clickable PDF page citations (Priority: P1)

As a single researcher working on a project in LexScholar, I want to create, read, edit, and delete local plain-text / Markdown-friendly notes inside my active research project and attach verified page citations to PDFs in that project so that I can record my own analysis alongside my sources and jump directly to the cited PDF page in a new browser tab.

**Why this priority**: Taking structured research notes tied directly to specific source pages is the core value of the project notebook. Without local CRUD, safe readable rendering, and verified clickable page citations, the researcher cannot use LexScholar to organize their own findings alongside their PDFs.

**Independent Test**: On a workspace with a research project and at least one associated PDF, open the project notebook in Brazilian Portuguese, create a note with a title, multi-paragraph Markdown-friendly text (including headings, lists, and blockquotes), and a verified page citation to an associated PDF, verify the note persists across reloads, verify embedded HTML/script text renders literally without executing, click the citation to open the PDF directly at that page in a new browser tab without disturbing the workspace, edit the note's text and citations, and confirm deletion removes the note only after explicit confirmation.

**Acceptance Scenarios**:

1. **Given** an active research project, **When** the researcher opens the project's **Caderno** (Notebook) and creates a new note with a non-empty title and plain-text / Markdown-friendly body (with or without citations), **Then** the note is saved locally to that project, appears in the project's note list ordered by most recently updated, displays its creation and last-updated timestamps in Brazilian Portuguese format, and remains available after reloading the workspace.
2. **Given** an active research project with associated PDFs, **When** the researcher adds one or more page citations (selecting a project PDF, a valid page number within that document's page range, and an optional short reference label) while creating or editing a note, **Then** LexScholar validates that the cited document belongs to the project and the page number is within range, saves the citations with the note, and displays each citation as a clickable link in Brazilian Portuguese format that opens the PDF at the cited page in a new browser tab while leaving the current notebook view intact.
3. **Given** a researcher enters raw HTML or script-like text (such as `<script>` tags or event-handler markup) inside a note title, body, or citation label, **When** the note is rendered for reading, **Then** headings, bullet lists, blockquotes, and paragraphs render cleanly as safe structured blocks while all raw markup is displayed strictly as literal text with zero script execution or raw HTML injection.
4. **Given** an existing project note, **When** the researcher edits its title, body, or citations and saves, **Then** the updated content and last-updated timestamp persist locally while the original creation timestamp is preserved, and switching projects never leaks notes or unsaved drafts from one project into another.
5. **Given** the researcher tries to save a note with a blank title, an out-of-range page number, a duplicate citation for the same document and page, or content exceeding configured length/count limits, **When** they submit the form, **Then** LexScholar rejects the save and displays a clear, actionable Brazilian Portuguese validation message without discarding the researcher's unsaved draft.
6. **Given** an existing project note, **When** the researcher clicks **Excluir** (Delete), **Then** LexScholar asks for explicit inline confirmation; cancelling keeps the note unchanged, and confirming permanently removes only that note without affecting any PDFs, summaries, or other notes.

---

### User Story 2 - Export project notes and preserve citation clarity when sources change (Priority: P2)

As a researcher who needs full ownership of my work and trustworthy scholarly traceability, I want all project notes and their citations to be included in the workspace library export archive in both structured metadata and human-readable files, and I want existing notes to remain intact with clear citation status if a cited PDF is later removed from the project or permanently deleted from the library.

**Why this priority**: Constitution Principles I and II require that user-authored research material be exportable outside LexScholar and that source references remain truthful when underlying documents change, rather than breaking silently or disappearing without disclosure.

**Independent Test**: Create notes with citations to project PDFs, verify removing a cited PDF from the project keeps the note intact and marks the citation as removed from the project while still opening the PDF from the library, verify permanently deleting a cited PDF from the library completes cleanly without failing, keeps the note intact, preserves the original filename and page number as a non-clickable unavailable citation, and allows editing the note's text; then export the workspace library archive (with at least one PDF in the library) and verify both the structured manifest and human-readable UTF-8 note files capture every note and accurate citation status (while a library with zero PDFs continues to report that the library is empty).

**Acceptance Scenarios**:

1. **Given** a workspace containing at least one PDF in the library and project notes (including projects whose notes have no currently associated PDFs), **When** the researcher exports the library archive, **Then** the archive includes every project note in both the structured manifest and a separate human-readable UTF-8 file per note organized under its project identifier using safe identifier-based paths (never untrusted user titles in file paths), clearly distinguishes researcher-authored notes from AI-generated summaries, and includes projects that own notes even if they currently have no associated PDFs.
2. **Given** a workspace containing zero PDFs in the library (whether or not project notes exist), **When** the researcher triggers library export, **Then** export continues to report that the library has no documents to export (`empty_library`), preserving the existing library-export precondition.
3. **Given** a note cites a PDF that is later removed from the project (while remaining in the shared library), **When** the researcher views the note or exports the library archive, **Then** the note remains readable and editable, the citation clearly discloses in Brazilian Portuguese that the document was removed from this project while still linking to the PDF in the library, and the export records that status alongside the PDF archive path.
4. **Given** a note cites a PDF that is later permanently deleted from the library, **When** library deletion runs, **Then** deletion succeeds without error, the note is preserved intact, the citation displays the originally recorded filename and page number as non-clickable text clearly labeled in Brazilian Portuguese as deleted from the library (never a broken link), the researcher can still edit the note's text or explicitly remove the stale citation, and the export records the citation as deleted with no PDF path.
5. **Given** a research project containing notes is removed at the storage level, **When** that project is deleted, **Then** all notes belonging exclusively to that project are cleanly removed together with the project without leaving orphaned notes.

---

### Edge Cases

- **Notes without PDFs**: A project with zero associated PDFs must still allow creating, editing, reading, and deleting text-only notes, showing clear Portuguese guidance in the citation picker that PDFs must be added to the project before linking page citations. When at least one PDF exists anywhere in the library, exporting the library archive still includes notes from projects with zero associated PDFs; when the entire library has zero PDFs, library export remains gated on having at least one PDF.
- **Editing a note that contains historical unavailable citations**: When editing the title or body of an existing note that already holds a citation to a previously unassociated or deleted PDF, saving must preserve unchanged historical citations (while still allowing the researcher to remove them explicitly), whereas any newly added or page-modified citation must reference a document currently associated with the project (and not pending library deletion) with a valid page number.
- **Concurrent library deletion pending**: While a PDF has an unfinished library deletion in progress, newly adding a citation to that PDF must be rejected so no citation is created against a document being deleted.
- **Untrusted note titles and filenames in exports**: Note titles or PDF filenames containing path separators (`../`, `/`, `\`), punctuation, accents, or whitespace must never affect archive entry paths or cause filename collisions; archive file paths must use canonical identifiers only while preserving original titles and filenames as metadata and inside file content.
- **Large notes and oversized payloads**: Note titles, bodies, citation labels, citation counts, and request payloads must enforce clear bounded limits and return clear Portuguese validation errors rather than truncating silently or exhausting local memory.
- **Cross-site & loopback security and zero-content logging**: All note creation, editing, and deletion actions must enforce local loopback-only access, origin validation, and antiforgery protection; private note text and titles must never be written to host logs or sent automatically to any external service or AI summary provider.
- **Stale navigation and rapid project switching**: Switching active projects or navigating between a note, a PDF summary, the library, or a linked manuscript must discard stale asynchronous responses from the previous project and keep the main workspace view consistent.

## Requirements *(mandatory)*

### Functional Requirements

- **FR-001**: System MUST allow a researcher to create, list, read, edit, and delete local notes scoped to an active research project, persisting all notes locally on disk across restarts and isolating notes strictly by project.
- **FR-002**: System MUST require every note to have a non-empty trimmed title (within defined length bounds) and support a plain-text / Markdown-friendly body (within defined length bounds), recording creation and last-updated UTC timestamps and ordering project notes by most recently updated first.
- **FR-003**: System MUST render researcher notes safely for reading using plain text or safe structured blocks (headings, bullet lists, blockquotes, and paragraphs) and MUST NEVER execute embedded scripts or render raw HTML from note titles, bodies, or citation labels.
- **FR-004**: System MUST allow attaching zero or more structured PDF page citations to a note (each identifying a project document, a 1-based page number, and an optional short label, without duplicate document-page pairs on the same note), validating on creation and on any newly added or changed citation that the document is currently associated with the project, is not pending library deletion, and the page number lies within the document's verified page range (`1` to page count).
- **FR-005**: System MUST record each cited document's original filename at save time and display available citations in Brazilian Portuguese format as clickable links that open the cited PDF directly at the cited page in a new browser tab without altering or leaving the active workspace tab.
- **FR-006**: System MUST require explicit inline confirmation before deleting a note and MUST leave all library documents, project associations, summaries, and other notes untouched when a note is deleted.
- **FR-007**: System MUST handle document removal and library deletion non-destructively for notes:
  - Removing a cited PDF from a project MUST preserve the note and its citation, disclosing in Brazilian Portuguese that the document is no longer in the project while retaining access to the library PDF.
  - Permanently deleting a cited PDF from the library MUST succeed without blocking deletion, MUST preserve the note and the citation's recorded filename and page number, MUST render the citation as non-clickable with a clear Brazilian Portuguese deleted-source disclosure, and MUST allow the researcher to continue editing the note's text or remove the stale citation.
- **FR-008**: System MUST cascade-delete a project's notes cleanly whenever that project itself is deleted, leaving zero orphaned notes in local storage.
- **FR-009**: System MUST include all stored project notes and their citations in the workspace library export archive in a single consistent snapshot whenever the library contains at least one PDF, emitting both structured metadata in the archive manifest and human-readable UTF-8 text files organized under safe identifier-based paths per project and including projects that own notes even when those projects have no associated documents, while keeping library export gated on having at least one PDF in the library (`empty_library` when zero PDFs exist).
- **FR-010**: System MUST clearly distinguish researcher-authored notes from AI-generated summaries in both the workspace UI and the exported archive (including archive documentation and structured metadata), never labeling user-authored notes as AI-generated and never sending note content to any AI summary service or external network endpoint.
- **FR-011**: System MUST present all notebook controls, validation errors, citation status disclosures, empty states, and confirmation prompts in clear Brazilian Portuguese consistent with existing workspace terminology, and MUST reject malformed or out-of-bounds input without losing the researcher's in-progress draft.
- **FR-012**: System MUST enforce loopback-only host restrictions, origin checks, and antiforgery protection on every state-changing note operation, reject unknown stored citation schema versions rather than silently omitting citations during export, and never write note titles, note bodies, or citation labels to host logs.

### Key Entities *(include if feature involves data)*

- **Project Note**: A researcher-authored local note belonging to exactly one research project, containing a unique identifier, project reference, required title, plain-text / Markdown-friendly body, ordered list of page citations, creation timestamp, and last-updated timestamp.
- **Note Citation**: A structured source reference attached to a project note, recording the cited document's identifier, the document's original filename snapshotted when saved, a 1-based page number, an optional short label, and a dynamically resolved availability status (`available` in project, `unassociated` from project but still in library, or `document_deleted` from library).

## Success Criteria *(mandatory)*

### Measurable Outcomes

- **SC-001**: On a local workspace, the researcher can create a project note with Markdown-friendly formatting and a verified PDF page citation, click the citation to open the PDF at that page in a new tab, edit the note, and verify persistence across a full workspace reload in under 2 minutes.
- **SC-002**: 100% of automated domain, contract, and browser tests verify that invalid citations (out-of-range pages, documents outside the project, documents pending deletion, duplicates) are rejected, raw HTML/script inputs produce zero script execution or raw HTML elements in the rendered DOM, and zero note content is written to host logs or sent to external/AI services.
- **SC-003**: Removing a cited PDF from a project or permanently deleting it from the library completes with 0% error rate, retains 100% of existing project notes intact, transitions citation availability status accurately (non-clickable with preserved filename/page when deleted), and still allows editing and saving the note.
- **SC-004**: 100% of stored project notes and their citations appear in the downloaded library export archive (when the library has at least one PDF) in both structured manifest metadata and human-readable UTF-8 files under safe identifier-based paths, including notes referencing unassociated or deleted PDFs, while workspaces with zero PDFs still return `409 empty_library`.
- **SC-005**: All notebook create, read, cite, edit, delete, source-deletion, and export flows work consistently in both Chromium and Firefox on Linux (x86-64) and macOS (ARM64) with Brazilian Portuguese copy.

## Assumptions

- **Single researcher, local workspace**: LexScholar remains a local single-researcher desktop/loopback web application on Linux (x86-64) and macOS (ARM64) with Chromium and Firefox; real-time collaboration, cloud note sync, rich WYSIWYG toolbars, tags, full-text search across all projects, and archive restore/import are out of scope for F010.
- **Feature independence**: F010 is completely independent of F007 (Google Docs) and F008 (other parallel features on `release/0.8.0`) and does not depend on or modify AI summary generation or Google Docs workflows.
- **No AI sending of notes**: Sending researcher notes to an AI summary or feedback provider is out of scope for F010 and would require a separate specification and explicit opt-in under Constitution Principle II.
- **Native PDF page navigation**: Just like existing summary citations, clicking a citation opens the cited PDF anchored to the cited page in a new browser tab; headless automated browsers verify the target tab address and PDF delivery, while native PDF viewer page jump remains verifiable in a regular desktop browser.
- **Size budget**: Scoped to two tightly focused user stories (P1 local note CRUD + verified clickable PDF citations; P2 library export integration + clean document removal/deletion handling) targeting 10–13 vertical-slice tasks so F010 ships cleanly on `release/0.8.0`.
