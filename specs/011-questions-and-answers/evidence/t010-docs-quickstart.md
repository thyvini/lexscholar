# Evidence: F011 T010 — Documentation Reconciliation & Quickstart Verification Map

- **Task**: `T010` (`$18c`)
- **Branch**: `docs/f011-reconciliation` (against `release/0.9.0`)
- **Reconciled Documentation**:
  - `docs/local-workspace.md` (added **Grounded questions and answers (`Perguntas`)** section and updated **Exporting and deleting**)
  - `docs/specification-index.md` (marked F010 `v0.8.0`, added F011 entry)
  - `docs/product/vision-roadmap.md` (marked F010 `v0.8.0`, marked F011 complete on `release/0.9.0`)
  - `docs/agents/codebase.md` (documented F011 Domain/Application/Infrastructure/Server/Client modules and `SummaryProviderAccess.EndRuns` fix)
  - `AGENTS.md` (updated active release branch to `release/0.9.0`)
  - `specs/011-questions-and-answers/tasks.md` (ticked `T010`)

## Quickstart & Acceptance Verification Map

| Quickstart Step | Spec Coverage | Automated Evidence & PRs on `release/0.9.0` |
| --- | --- | --- |
| 1. Open **Perguntas**, select scope (`Projeto ativo` / `Documento` / `Biblioteca`), submit question | FR-001..003, SC-001 | `T001` ([t001-domain.md](t001-domain.md), PR #289), `T002` ([t002-application.md](t002-application.md), PR #291), `T005` ([t005-client-state.md](t005-client-state.md), PR #290), `T006` ([t006-client-us1.md](t006-client-us1.md), PR #295) |
| 2. Cloud confirmation preview (exact filenames & page numbers, cancel preserves draft, confirm sends exact `approvedPassages`; local auto-proceed) | FR-005, FR-006, SC-001, SC-004 | `T004` ([t004-endpoints.md](t004-endpoints.md), PR #293), `T006` ([t006-client-us1.md](t006-client-us1.md), PR #295), `T008` ([t008-lifecycle-export.md](t008-lifecycle-export.md), PR #296) |
| 3. Grounded PT-BR answer, AI notice, provenance, strict verified `_blank`/`noopener` `#page={N}` links, zero raw HTML | FR-007..009, SC-001, SC-002 | `T001` (PR #289), `T002` (PR #291), `T006` (PR #295, Chromium + Firefox) |
| 4. Zero-evidence short-circuit (0 outbound AI calls, 0 rows persisted) | FR-004, SC-003 | `T002` (PR #291), `T004` (PR #293), `T006` (PR #295, Chromium + Firefox) |
| 5. Persisted history reload, `unassociated` / `document_deleted` resilience, project cascade, Google Docs isolation, zero-content logging, confirmed delete, `LibraryExport` ZIP (`manifest.json` `"questions"` + `questions/{id}.md`) | FR-010..014, SC-004, SC-005 | `T003` ([t003-storage.md](t003-storage.md), PR #292), `T007` ([t007-export.md](t007-export.md), PR #294), `T008` ([t008-lifecycle-export.md](t008-lifecycle-export.md), PR #296), `T009` ([t009-client-us2.md](t009-client-us2.md), PR #297, Chromium + Firefox) |
| 6. Dual-lane CI (`linux-x64` + `macos-arm64`) full suite green with zero skips | Constitution IV | Verified on every code PR (#289–#297) on `release/0.9.0`; docs-only PR fast-paths through `CI/changes` + `gpt-review`. |

## Accepted Risks & Minor Review Notes
- Accepted P2 accessibility note from PR #295 (`QuestionsView.fs` cloud confirmation uses `div role="alertdialog"` rather than native `<dialog>`).
- No constitution amendments required.
