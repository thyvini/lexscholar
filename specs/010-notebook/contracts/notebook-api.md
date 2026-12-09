# HTTP & Export Contract: Project Notebook (F010)

**Feature**: [spec.md](../spec.md) · **Data Model**: [data-model.md](../data-model.md)

All HTTP routes are served on loopback (`127.0.0.1`) under `HostSecurity`. Every `POST`, `PUT`, and `DELETE` route requires a valid loopback `Host`, same-origin `Origin` header, and valid `X-CSRF-TOKEN` (from `GET /api/antiforgery`). All `/api/projects/{projectId:guid}/notes*` responses MUST include `Cache-Control: no-store`. Host logs and error responses MUST NEVER include note titles, note bodies, or citation labels.

---

## 1. Project Notes Routes

### Common Note Response Shape (`NoteDto`)

```json
{
  "id": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
  "projectId": "11111111-2222-3333-4444-555555555555",
  "title": "Revisão metodológica",
  "body": "## Hipótese\nTexto da nota em formato simples.",
  "createdUtc": "2026-12-09T18:00:00.0000000Z",
  "updatedUtc": "2026-12-09T18:15:00.0000000Z",
  "citations": [
    {
      "documentId": "99999999-8888-7777-6666-555555555555",
      "documentFileName": "artigo.pdf",
      "pageNumber": 4,
      "label": "Definição principal",
      "status": "available",
      "contentUrl": "/api/documents/99999999-8888-7777-6666-555555555555/content#page=4"
    },
    {
      "documentId": "77777777-6666-5555-4444-333333333333",
      "documentFileName": "removido.pdf",
      "pageNumber": 2,
      "label": null,
      "status": "unassociated",
      "contentUrl": "/api/documents/77777777-6666-5555-4444-333333333333/content#page=2"
    },
    {
      "documentId": "55555555-4444-3333-2222-111111111111",
      "documentFileName": "excluido.pdf",
      "pageNumber": 9,
      "label": "Trecho histórico",
      "status": "document_deleted",
      "contentUrl": null
    }
  ]
}
```

- `citations[].status`: `"available" | "unassociated" | "document_deleted"`.
- `citations[].contentUrl`: `"/api/documents/{documentId:D}/content#page={pageNumber}"` when `status` is `"available"` or `"unassociated"`; `null` when `status` is `"document_deleted"`.

### `GET /api/projects/{projectId:guid}/notes`
Lists all notes belonging to `projectId`, ordered by `updatedUtc` descending, then `id` ascending.

- **200 OK**:
```json
{
  "notes": [ /* NoteDto[] */ ]
}
```
- **404 Not Found** (`application/problem+json`, `code: "project_not_found"`): unknown `projectId`.

### `GET /api/projects/{projectId:guid}/notes/{noteId:guid}`
Returns a single note belonging to `projectId` with dynamically resolved citation statuses.

- **200 OK**: `NoteDto`
- **404 Not Found**:
  - `code: "project_not_found"` — unknown `projectId`.
  - `code: "note_not_found"` — note does not exist or belongs to a different project.

### `POST /api/projects/{projectId:guid}/notes`
Creates a new note in `projectId` under `LibraryCoordination.Mutation`. Body cap: **256 KiB (`262_144` bytes)**.

- **Request**:
```json
{
  "title": "Revisão metodológica",
  "body": "## Hipótese\nTexto da nota.",
  "citations": [
    {
      "documentId": "99999999-8888-7777-6666-555555555555",
      "pageNumber": 4,
      "label": "Definição principal"
    }
  ]
}
```
  - `body`: optional (defaults to `""` when omitted or null).
  - `citations`: optional (defaults to `[]` when omitted or null).
  - `citations[].label`: optional nullable string.
  - Any `documentFileName`, `status`, or `contentUrl` supplied by the client is ignored; the server always snapshots `OriginalFileName` from `LibraryDocuments`.
  - Malformed JSON or wrong JSON value types (non-object root, non-string `title`/`body`/`label`, non-array `citations`, non-object citation entry) return `400 invalid_note` with `reason: "invalid_request"`; unparseable/empty `documentId` returns `"invalid_citation_document"`; non-integer or `< 1` `pageNumber` returns `"invalid_citation_page"`.
- **201 Created** (`Location: /api/projects/{projectId:D}/notes/{noteId:D}`): `NoteDto`.
- **400 Bad Request** (`application/problem+json`, `code: "invalid_note"`):
  - Extension `reason` is one of:
    - `"missing_title"`
    - `"title_too_long"`
    - `"body_too_long"`
    - `"too_many_citations"`
    - `"duplicate_citation"`
    - `"invalid_citation_document"`
    - `"invalid_citation_page"`
    - `"citation_label_too_long"`
    - `"citation_document_not_in_project"`
    - `"citation_page_out_of_range"`
    - `"invalid_request"`
    - `"request_too_large"`
- **404 Not Found** (`code: "project_not_found"`): unknown `projectId`.

### `PUT /api/projects/{projectId:guid}/notes/{noteId:guid}`
Updates an existing note in `projectId` under `LibraryCoordination.Mutation`. Body cap: **256 KiB (`262_144` bytes)**. Preserves `createdUtc`, refreshes `updatedUtc`.

- **Request**: same JSON shape as `POST /api/projects/{projectId:guid}/notes`.
- **Citation preservation rule**:
  - Unchanged historical `(documentId, pageNumber)` pairs already stored on `{noteId}` are retained with their snapshotted `documentFileName` (even if the document was later unassociated or deleted from the library), and their optional `label` may be edited or the citation may be removed.
  - Any newly added or page-changed `(documentId, pageNumber)` pair MUST reference a document currently associated with `projectId`, not pending library deletion, with `1 <= pageNumber <= PageCount`.
- **200 OK**: updated `NoteDto`.
- **400 Bad Request** (`code: "invalid_note"`): same `reason` enum as `POST`.
- **404 Not Found**:
  - `code: "project_not_found"` — unknown `projectId`.
  - `code: "note_not_found"` — note does not exist or belongs to a different project.

### `DELETE /api/projects/{projectId:guid}/notes/{noteId:guid}`
Permanently deletes `{noteId}` from `projectId` under `LibraryCoordination.Mutation`. Does not modify library documents, associations, summaries, or other notes.

- **204 No Content**: note deleted.
- **404 Not Found**:
  - `code: "project_not_found"` — unknown `projectId`.
  - `code: "note_not_found"` — note does not exist or belongs to a different project.

---

## 2. `LibraryExport` ZIP Contract Additions (`POST /api/library/export`)

Existing `POST /api/library/export` route, security headers, streaming file-backed archive lifecycle, and `documents` / `projects` / `associations` manifest fields remain backward-compatible (`format: "lexscholar-library"`, `version: 1`).

### Empty-Archive Rule
- Remains gated on having at least one PDF in the library: returns `409 Conflict` (`code: "empty_library"`) whenever `documents` is empty, even if `notes` is non-empty (owner decision, 2026-12-09).
- When `documents` has at least one PDF, returns `200 OK` (`application/zip`) containing `README.txt`, `manifest.json`, PDFs, summaries, and `notes/{projectId:D}/{noteId:D}.md` entries for every stored project note (including notes in projects with zero associated PDFs).

### `manifest.json` Additions
- Top-level keys (alphabetical): `["associations", "documents", "format", "notes", "projects", "version"]`.
- `projects`: includes every project referenced by at least one association **or** at least one note (projects with neither associations nor notes remain excluded).
- `notes`: array sorted by `(projectId, createdUtc, id)`:

```json
{
  "id": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
  "projectId": "11111111-2222-3333-4444-555555555555",
  "title": "Revisão metodológica",
  "body": "## Hipótese\nTexto da nota.",
  "createdUtc": "2026-12-09T18:00:00Z",
  "updatedUtc": "2026-12-09T18:15:00Z",
  "markdownPath": "notes/11111111-2222-3333-4444-555555555555/aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee.md",
  "citations": [
    {
      "documentId": "99999999-8888-7777-6666-555555555555",
      "documentFileName": "artigo.pdf",
      "pageNumber": 4,
      "label": "Definição principal",
      "status": "available",
      "pdfPath": "pdf/99999999-8888-7777-6666-555555555555.pdf"
    },
    {
      "documentId": "55555555-4444-3333-2222-111111111111",
      "documentFileName": "excluido.pdf",
      "pageNumber": 9,
      "label": null,
      "status": "document_deleted",
      "pdfPath": null
    }
  ]
}
```

- `citations[].pdfPath`: `"pdf/{documentId:D}.pdf"` when `status` is `"available"` or `"unassociated"`; `null` when `status` is `"document_deleted"`.

### Human-Readable UTF-8 Note Files (`notes/{projectId:D}/{noteId:D}.md`)
- Always uses canonical UUID-only paths (`notes/{projectId:D}/{noteId:D}.md`), never untrusted user titles.
- UTF-8 without BOM containing:
  - `# {Title}`
  - Project name, project ID, note ID, `Criada em` (UTC ISO-8601), `Atualizada em` (UTC ISO-8601)
  - `## Citações` section listing every citation with filename, `p. {pageNumber}`, optional label, and explicit PDF archive path or unavailable disclosure (`[Removido deste projeto; disponível em pdf/{id}.pdf]` / `[Documento excluído da biblioteca]`), or `Nenhuma citação vinculada.` when empty
  - `## Conteúdo` section containing the researcher's verbatim note body.

### `README.txt` Update
Retains all existing required notices (`Gerado para sua revisão. Não verificado.`, `contadas a partir de 1`, `não oferece restauração no LexScholar`) and adds a clear line distinguishing researcher-authored notes:
- `Notas: redigidas pelo pesquisador em notes/<projeto>/<nota>.md.`
