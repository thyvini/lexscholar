# Quickstart Validation Guide: F010 — Project Notebook

**Feature**: [spec.md](spec.md) · **Contract**: [notebook-api.md](contracts/notebook-api.md) · **Data Model**: [data-model.md](data-model.md)

## Prerequisites

- .NET SDK pinned in `global.json`
- Playwright browsers installed (`scripts/install-browsers.sh`) for Chromium and Firefox journeys
- Zero external services or network accounts required (100% local SQLite + loopback host)

## Automated Verification

```sh
scripts/check.sh T001 T002 ...   # targeted vertical slices during development
dotnet build LexScholar.sln -c Release --no-restore -warnaserror
dotnet test --solution LexScholar.sln --configuration Release
```

## End-to-End Researcher Validation Scenarios

### 1. Create, Read, Cite, Edit, and Confirm-Delete Project Notes (SC-001, SC-002, SC-005)
1. Start LexScholar on a clean local workspace (`http://127.0.0.1:5000`), create a research project, import a multi-page PDF (`tests/Fixtures/valid.pdf` or a multi-page fixture), and associate it with the project.
2. Open **Caderno** in the active project's sidebar.
3. Click **Nova nota**, enter a title, Markdown-friendly body (`## Hipótese`, `- Item 1`, `> Citação`, plus a literal `<script>alert('xss')</script>` string), attach a citation pointing to the associated PDF page `1` with an optional label, and save.
4. Verify the saved note appears in the project's notes list, renders headings/lists/quotes cleanly while displaying `<script>alert('xss')</script>` literally as plain text (zero script execution), and persists across a full browser reload.
5. Click the citation link (`artigo.pdf — p. 1`) and verify it opens a new browser tab (`_blank`/`noopener`) targeting `/api/documents/{id}/content#page=1` while leaving the workspace notebook tab intact.
6. Verify invalid inputs (blank title, out-of-range page number, duplicate citation) display clear Brazilian Portuguese errors without erasing the researcher's draft.
7. Edit the note's title and body, save, and verify `Atualizada em` updates while `Criada em` stays unchanged.
8. Switch to a second project and verify the first project's notes do not appear in the second project.
9. Click **Excluir**, verify cancelling keeps the note, then click **Excluir** and confirm to permanently remove only that note.

### 2. Source Removal, Library Deletion Resilience, and `LibraryExport` ZIP (SC-003, SC-004, SC-005)
1. Create a note citing a project PDF on page `1`.
2. Remove that PDF from the project (leaving it in the shared library), reopen the note, and verify the citation displays `"Removido deste projeto (disponível na biblioteca)"` while remaining clickable and allowing note edits.
3. Permanently delete that PDF from the library via the Library deletion workflow: verify deletion completes cleanly with zero errors, the note remains intact, the citation renders non-clickable with its preserved filename, page number, and `"Documento excluído da biblioteca"`, and editing + saving the note's text still succeeds while preserving that historical citation.
4. With at least one remaining PDF in the library, click **Exportar biblioteca** and inspect the downloaded `lexscholar-library.zip` (and verify that a workspace with zero PDFs still reports an empty library):
   - `README.txt` clearly distinguishes researcher-authored notes from AI-generated summaries.
   - `manifest.json` keeps `format: "lexscholar-library"`, `version: 1`, includes the note's project in `projects`, and includes the note and its citations (with accurate `status` and `pdfPath`) in `notes`.
   - `notes/<projectId>/<noteId>.md` exists under a safe UUID-only path with readable UTF-8 metadata, citations, and verbatim body text.
5. Verify zero note titles, bodies, or citation labels appear in host logs, and zero calls are issued to any AI summary provider (`FakeChatService`).
