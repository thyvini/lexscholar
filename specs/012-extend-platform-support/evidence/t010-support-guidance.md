# T010 — Reconcile support guidance to evidence

- **Candidate verified:** `release/0.5.3` commit `60d5f6f78d92d56e69376a2d64f9a254d0ac07f2`
  - **Dual-lane CI ([T008](t008-dual-lane-ci.md), [run 47377674213](https://github.com/thyvini/lexscholar/actions/runs/47377674213)):**
    - `linux-x64`: Ubuntu `24.04.5 LTS` (`x86_64`), `Microsoft.AspNetCore.App 10.0.15`, Playwright `chromium-1248` & `firefox-1555`, `1,211` total / `0` failed / `0` skipped, archive SHA-256 `0c62a2db02ad67831ac93f5b0383bcf5af3386da5047a2e340b8ee84c63886bb`.
    - `macos-arm64`: macOS `15.8.2` Build `24H232` (`arm64`), `Microsoft.AspNetCore.App 10.0.15`, Playwright `chromium-1248` & `firefox-1555`, `1,211` total / `0` failed / `0` skipped, archive SHA-256 `7da4bd38b4ca1b2c542751997adf0b9063f11f63479be638b570dc13c3edf4c7`.
  - **Owner physical Apple Silicon Mac smoke ([T009](t009-owner-smoke.md)):**
    - macOS `26.6.2` (`ARM64`), `.NET 10`, current Firefox and Chromium browsers against the `60d5f6f` macOS candidate archive (`7da4bd38...`).

## Reconciled documents

- `docs/local-workspace.md`: updated supported platforms to Linux (`x86-64`) and macOS (`Apple Silicon / ARM64`) with Firefox and Chromium, added clear ASP.NET Core 10 runtime prerequisites and publish-folder launch steps, distinguished hosted CI from owner physical-machine smoke without minimum-version or range wording, and preserved all Linux, security, consent, export, and deletion guidance.
- `docs/product/vision-roadmap.md`: updated platform status from target-only to supported for Linux x86-64 and macOS ARM64 with links to `docs/local-workspace.md` and `specs/012-extend-platform-support/tasks.md`.
- `docs/specification-index.md`: added F012 delivery provenance row distinguishing `T008` dual-lane CI from `T009` owner physical Mac smoke.
- `docs/agents/codebase.md`: updated `DataDirectoryLock.fs`, `DocumentStore.fs`, and added the F012 platform packaging / dual-lane verification summary (`package-workspace.sh`, `PublishedWorkspaceJourneyTests.fs`, `ProcessLockTests.fs`, `WorkspaceDbTests.fs`, `ProcessHarness.fs` 30s deadline, `.github/workflows/ci.yml`).
- `AGENTS.md`: updated supported platforms and dual-lane CI description.
- `specs/012-extend-platform-support/quickstart.md`: updated status banner to reflect verified candidate `60d5f6f` (`T008` + `T009`) while keeping repeatable verification steps intact.
- `specs/012-extend-platform-support/tasks.md`: ticked `T009` and `T010` with evidence links.

## `speckit-analyze` consistency check and verdicts

Read-only cross-artifact check across `spec.md`, `plan.md`, `tasks.md`, and `.specify/memory/constitution.md` (`100%` FR-001–005 and SC-001–004 coverage across `T001`–`T011`, `0` CRITICAL issues, `0` constitution violations):

| ID | Category | Severity | Location(s) | Summary | Verdict |
|---|---|---|---|---|---|
| C1 | Coverage / Granularity | MEDIUM | `spec.md` FR-005, `evidence/t009-owner-smoke.md` | Physical Apple Silicon Mac smoke records `macOS 26.6.2 (ARM64)`, `.NET 10`, and latest Firefox/Chromium rather than exact minor browser/runtime patch strings or per-browser inline-vs-download notes for **Abrir PDF**. | **Accepted risk (owner-directed)** — owner explicitly decided on 2026-12-04 not to log minor browser/runtime patch versions for manual smoke; exact CI versions (`Microsoft.AspNetCore.App 10.0.15`, Playwright `chromium-1248`, `firefox-1555`) remain recorded in `t008-dual-lane-ci.md` (`run 47377674213`), and the limitation is stated explicitly in `t009-owner-smoke.md`. |
| F1 | Historical wording | LOW | `spec.md:L3`, `plan.md:L3` | Historical planning-branch headers still say "not a support announcement" / "verification gates remain open". | **Overkill** — per `docs/specification-index.md`, historical planning artifacts are preserved rather than rewritten; current delivery status is recorded in `docs/specification-index.md`, `tasks.md`, and `docs/local-workspace.md`. |

## Verification

- Documentation and evidence reconciliation only (no runtime or code changes beyond `60d5f6f`, which passed dual-lane CI in `run 47377674213`).
- PR dual-lane CI (`linux-x64`, `macos-arm64`, `build-and-test`) and `gpt-review` gate merge into `release/0.5.3`.
