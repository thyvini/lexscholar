# Quickstart & Validation Guide: Grounded Questions and Answers (F011)

**Feature**: `011-questions-and-answers` | **Target Release**: `v0.9.0` (`release/0.9.0`)

## Prerequisites

- Local workspace running on `127.0.0.1:5000` (`dotnet run --project src/LexScholar.Server`).
- At least one research project with indexed PDFs (and optionally an image-only PDF to verify partial coverage disclosure).
- An AI provider configured via **Serviço de resumo** (cloud preset to test off-machine preview confirmation, or local Ollama/loopback endpoint to test direct local execution).

## Validation Walkthrough

1. **Open Perguntas (US1)**:
   - Open **Perguntas** in the workspace, choose scope (`Projeto ativo`, `Documento`, or `Biblioteca`), and submit a Brazilian Portuguese question supported by indexed PDF pages.
2. **Verify Cloud Confirmation Preview (Q2)**:
   - With a cloud provider configured, confirm that LexScholar pauses before sending and shows the provider label, service host, model, and the exact list of PDF filenames and page numbers about to leave the machine.
   - Cancel once and verify no request is sent and the question draft is preserved.
   - Resubmit and confirm sending.
3. **Verify Grounded Answer & Clickable Citations (US1)**:
   - Confirm the answer appears in Brazilian Portuguese with an explicit AI-assistance notice, provenance metadata (provider, host, model, timestamp, inspected passage/document count), and clickable `#page={N}` citation links opening in a new tab without disturbing the workspace.
   - Verify raw HTML/script text renders literally with zero script execution.
4. **Verify Zero-Evidence Short-Circuit (US1)**:
   - Ask a question whose terms do not match any indexed PDF page in the selected scope.
   - Confirm LexScholar immediately discloses insufficient evidence in Brazilian Portuguese with zero outbound AI calls and no empty entry saved.
5. **Verify Persisted History, Deletion Resilience & Export (US2)**:
   - Reload the workspace and confirm the saved Q&A entry remains in **Perguntas** history.
   - Remove a cited PDF from the project and verify its citation updates to the `unassociated` disclosure while staying clickable.
   - Permanently delete a cited PDF from the library and verify deletion succeeds cleanly while the saved Q&A entry remains readable with the deleted citation shown as non-clickable text preserving original filename and page number.
   - Delete a saved Q&A entry and verify inline confirmation is required.
   - Export the library archive (with at least one PDF in the library) and verify `manifest.json` `"questions"`, `questions/{entryId}.md`, and `README.txt` accurately record every saved Q&A entry and distinguish AI-generated Q&A from researcher-authored notes and document summaries.
6. **Verify Automated Suite**:
   - Task-scoped checks: `scripts/check.sh T001 T002 T003 T004 T005 T006 T007 T008 T009`
   - Dual-lane CI (`linux-x64` + `macos-arm64`) full suite green with zero skips.
