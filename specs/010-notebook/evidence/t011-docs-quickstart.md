# Evidence: T011 — Documentation Reconciliation & Quickstart Validation (F010)

## Scope

Documentation-only reconciliation (markdown only; no `.fs`, `.fsproj`, `.css`, `.json`, or workflow files changed, so this PR takes the docs fast CI path):

- `docs/local-workspace.md`: **Caderno** project notebook — local project-scoped plain-text/Markdown-friendly notes in the `ProjectNotes` table in `workspace.sqlite`, safe structured block rendering (zero raw HTML), verified clickable PDF page citations opening `/api/documents/{id}/content#page={n}` in a new tab, the citation status lifecycle on document removal (`"Removido deste projeto (disponível na biblioteca)"`, still clickable) or permanent library deletion (`"Documento excluído da biblioteca"`, non-clickable with preserved filename/page while the note stays editable), and `LibraryExport` ZIP inclusion (`manifest.json` `"notes"` plus UTF-8 `notes/<projectId>/<noteId>.md`, still requiring at least one PDF in the library); also aligned the F008 search scope labels with the actual UI buttons (**Projeto atual**, **Este documento**, **Biblioteca compartilhada**).
- `docs/specification-index.md`: F010 (`specs/010-notebook/`) marked Complete on `release/0.8.0` (`T001`–`T011`, pending release); F008 updated to v0.7.0.
- `docs/agents/codebase.md`: F010 code map and patterns — `src/LexScholar.Domain/Notebook.fs`, `src/LexScholar.Application/Notebook.fs`, `src/LexScholar.Infrastructure/Migrations/ProjectNotes.fs` (`20261210000000_ProjectNotes`) & `ProjectNoteRepository.fs`, `src/LexScholar.Infrastructure/LibraryExportSnapshot.fs` & `LibraryExport.fs`, `src/LexScholar.Server/NotebookEndpoints.fs` (256 KiB cap, `Cache-Control: no-store`, `LibraryCoordination.Mutation`), and `src/LexScholar.Client/Notebook.fs` & `NotebookView.fs` (thin `App.fs` seam).
- `docs/product/vision-roadmap.md`: F007 (v0.6.0), F008 (v0.7.0), and F010 (Complete on `release/0.8.0`) rows updated consistently.
- `AGENTS.md`: active release branch pointer `release/0.7.0` → `release/0.8.0` (no other section touched).

## Quickstart Scenario Mapping

Every step in [`quickstart.md`](../quickstart.md) maps to automated tests verified in the `T001`–`T010` evidence (PRs #275–#284). No step relies on manual-only verification, and no CI run IDs are claimed beyond what the per-slice evidence records (each slice records its dual-lane native `linux-x64` + `macos-arm64` CI on its PR against `release/0.8.0` without per-run IDs).

### Scenario 1 — Create, read, cite, edit, and confirm-delete project notes (SC-001, SC-002, SC-005)

| Quickstart step | Verified by |
|---|---|
| Clean workspace; create a project, import a multi-page PDF, associate it with the project | T006 ([evidence](t006-notebook-ui.md): journey creates/selects a project against an isolated in-process host); T007 ([evidence](t007-notebook-citations.md): citation journeys import and associate a PDF) |
| Open **Caderno** in the active project's sidebar | T006 (`.notebook-open` sidebar seam + `notebook-view` in Chromium and Firefox) |
| **Nova nota**: title, Markdown-friendly body (`## Hipótese`, `- Item 1`, `> Citação`, literal `<script>alert('xss')</script>`), citation to page 1 with optional label | T006 (headings/lists/quotes + literal `<script>window.__xss=1</script>` canary in title and body); T001 ([evidence](t001-notebook-domain.md): `NoteBlock` parser, citation input bounds); T007 (PDF citation picker: project-PDF select, page, optional label) |
| Saved note renders cleanly, script text literal with zero execution, persists across reload | T001 (raw HTML treated as literal text); T006 (5 safe blocks, `window.__xss` undefined, zero `script` elements in the note DOM, reload persistence — both browsers) |
| Citation link (`artigo.pdf — p. 1`) opens `/api/documents/{id}/content#page=1` in a new tab (`_blank`/`noopener`), workspace tab intact | T001 (`contentUrl` for `Available`); T007 (new-tab popup targeting `#page=1`, both browsers) |
| Invalid inputs (blank title, out-of-range page, duplicate citation) show clear Portuguese errors without erasing the draft | T001 (validation bounds/reasons); T002 ([evidence](t002-notebook-app.md): 3-step precedence, duplicate rejection); T005 ([evidence](t005-notebook-client.md): draft-preserving Elmish validation); T007 (invalid-page/duplicate journeys retaining draft input) |
| Edit title/body; `Atualizada em` updates, `Criada em` unchanged | T002 (update preserves `CreatedUtc`, refreshes `UpdatedUtc`); T006 (edit journey asserting the creation timestamp text is unchanged) |
| Second project does not show the first project's notes | T004 ([evidence](t004-notebook-server.md): `404` project/note isolation); T005 (project-switch draft/selection clearing, stale-response discard); T007 (cross-project isolation journey) |
| **Excluir**: cancel keeps the note; confirm removes only that note | T005 (inline `ConfirmingDelete` state); T006 (cancel-then-confirm journey; PDFs/summaries untouched) |

### Scenario 2 — Source removal, library deletion resilience, and `LibraryExport` ZIP (SC-003, SC-004, SC-005)

| Quickstart step | Verified by |
|---|---|
| Note citing a project PDF on page 1 | T007 (citation attachment journey, both browsers) |
| Remove the PDF from the project: `"Removido deste projeto (disponível na biblioteca)"`, still clickable, note editable | T002 (dynamic `Unassociated` resolution with preserved `contentUrl`); T005 (Portuguese status copy, refresh preserving selection); T009 ([evidence](t009-notebook-lifecycle.md): unassociation preserves `contentUrl` and allows text edits); T010 US2 journey (both browsers, on the T010 slice) |
| Permanently delete the PDF from the library: deletion succeeds, note intact, citation non-clickable with preserved filename/page and `"Documento excluído da biblioteca"`, text edits still save | T009 (F002 permanent deletion → `document_deleted`, `contentUrl = null`, snapshotted filename retained, new citations to pending/deleted documents rejected while historical citations survive edits); T010 US2 journey (both browsers, on the T010 slice) |
| **Exportar biblioteca** with ≥1 PDF: `README.txt` distinguishes notes from summaries; `manifest.json` (`format: "lexscholar-library"`, `version: 1`, note-owning project in `projects`, note + citations with accurate `status`/`pdfPath` in `notes`); `notes/<projectId>/<noteId>.md` UTF-8 under safe UUID-only paths; projecting cascade leaves zero orphans | T008 ([evidence](t008-notebook-export.md): WAL-consistent snapshot, `"notes"` manifest, UUID-only paths, all three citation statuses, unknown citation version fails closed); T009 (HTTP export contract incl. project cascade, both ≥1-PDF inclusion and zero-PDF `409 empty_library`); T010 US2 journey (valid `lexscholar-library.zip` download matching active and deleted citations, both browsers, on the T010 slice) |
| Zero-PDF workspace still reports an empty library | T008 (`EmptyLibrary` even with notes present); T009 (`409 empty_library` via `POST /api/library/export`) |
| Zero note titles/bodies/citation labels in host logs; zero AI-provider calls | T004 (`CapturingProvider` zero-content-log contract tests); T007 (zero requests to `FakeChatService` across citation journeys) |

## Slice / PR Provenance (`release/0.8.0`)

| Slice | Evidence | PR |
|---|---|---|
| T001 — Domain `Notebook.fs` | [t001-notebook-domain.md](t001-notebook-domain.md) | #275 |
| T002 — Application `Notebook.fs` | [t002-notebook-app.md](t002-notebook-app.md) | #276 |
| T003 — `ProjectNotes` migration + repository | [t003-notebook-storage.md](t003-notebook-storage.md) | #277 |
| T004 — Server `NotebookEndpoints.fs` | [t004-notebook-server.md](t004-notebook-server.md) | #279 |
| T005 — Client Elmish `Notebook.fs` + copy | [t005-notebook-client.md](t005-notebook-client.md) | #278 |
| T006 — `NotebookView.fs` CRUD/rendering + journeys | [t006-notebook-ui.md](t006-notebook-ui.md) | #281 |
| T007 — Citation picker + clickable citations + journeys | [t007-notebook-citations.md](t007-notebook-citations.md) | #283 |
| T008 — `LibraryExport` notes/manifest | [t008-notebook-export.md](t008-notebook-export.md) | #280 |
| T009 — Lifecycle (removal/deletion/cascade) + export contract | [t009-notebook-lifecycle.md](t009-notebook-lifecycle.md) | #282 |
| T010 — Export copy + US2 browser journeys | [t010-notebook-export-ui.md](t010-notebook-export-ui.md) | #284 |

Per-slice evidence records the dual-lane CI verification without per-run IDs, so no run IDs are invented here. This T011 PR itself is docs-only and runs the fast-path `build-and-test` plus `gpt-review`.

## Limitations

- All verification is automated (`TemporaryWorkspace`, synthetic fixtures, `FakeChatService`); no real research PDFs, live providers, or owner manual acceptance are claimed. Browser evidence verifies the new-tab target address and PDF delivery; native PDF viewer page-jump rendering remains the browser's own behavior.
- T011 changes documentation only — no code was re-run for this task beyond the docs fast-path CI on this PR.
