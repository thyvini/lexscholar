# T008 — Dual-lane native Linux x86-64 and macOS ARM64 CI

Merged into `release/0.5.3` via [PR #220](https://github.com/thyvini/lexscholar/pull/220) (head `189d1b4713e473a8647e7fe118e3a3b5dda4f15a`, merge commit `2f23a47`).

## Scope and traceability

- `.github/workflows/ci.yml`: dual-lane matrix (`linux-x64` on `ubuntu-24.04`, `macos-arm64` on `macos-15`, `fail-fast: false`, no `continue-on-error`), per-lane OS/architecture checks, OpenCode permissions + package path regressions, warning-as-error restore/build, Playwright Chromium + Firefox install and version logging, single per-lane Release candidate archive publish + SHA-256 digest + retained artifact upload (`if-no-files-found: error`), full solution suite executed against `LEXSCHOLAR_CANDIDATE_ARCHIVE` with zero-skip / non-zero-total enforcement, `scripts/check.sh T022`, and `build-and-test` gate job requiring both native lanes to succeed.
- `scripts/check.sh`: replaced Bash 4 `mapfile` and GNU `sed \x1B` with portable Bash 3.2 / BSD `sed` equivalents so `scripts/check.sh T022` runs natively on `macos-15`.
- Additional test fixes outside T008's initial file list (documented per PR #220 `gpt-review` P2):
  - `tests/RunnerSmoke.fs`: updated from Linux-only to accept Linux or macOS ARM64 (had failed all 5 test assemblies in the initial macOS full-suite run `47255814772`).
  - `tests/LexScholar.Browser.Tests/LibraryDeletionJourneyTests.fs` (lines 120, 161, 269): await `Ui.enterWorkspace page` after `page.ReloadAsync()` before clicking `Biblioteca` (fixed the Firefox reload-readiness race observed in run `47255814772`).

## Local and gate sensitivity checks

- `bash -n scripts/check.sh`, `./scripts/check.sh` (`Build OK.`), `LexScholar.Domain.Tests` (`93/93`), `python3 tests/test_opencode_permissions.py` (`OK`), `bash tests/scripts/package-workspace-tests.sh` (`4 passed`), and Ruby `YAML.load_file(".github/workflows/ci.yml")` passed.
- Gate failure demonstrations:
  - Missing candidate archive: covered by `PublishedWorkspaceJourneyTests` (`explicitly missing candidate is rejected rather than rebuilt`) and `test -f "$LEXSCHOLAR_CANDIDATE_ARCHIVE"` in `ci.yml`.
  - Skipped/empty test protection: local log-parser sensitivity check confirmed `skipped: 1` and `total: 0` both exit non-zero while ANSI-colored `total: 1211, failed: 0, skipped: 0` passes.
  - Gate propagation: [run 47255814772](https://github.com/thyvini/lexscholar/actions/runs/47255814772) demonstrated that a failure in `native-suite (macos-arm64)` while `linux-x64` passed caused `build-and-test` to fail (`5s`).

## Dual-lane CI pass ([run 47259576660](https://github.com/thyvini/lexscholar/actions/runs/47259576660))

Both lanes executed against PR merge commit `18bb714785752c11aa5ae6c6e771b0193a22446a` (PR head `189d1b4713e473a8647e7fe118e3a3b5dda4f15a`) with `build-and-test` (`job 144805273211`) concluding `SUCCESS`:

| Lane | OS & Architecture | .NET SDK / Runtime | Playwright Browsers | Full Suite (`LEXSCHOLAR_CANDIDATE_ARCHIVE`) | `scripts/check.sh T022` | Candidate Archive & SHA-256 |
|---|---|---|---|---|---|---|
| `linux-x64` ([job](https://github.com/thyvini/lexscholar/actions/runs/47259576660/job/144795419215)) | Ubuntu 24.04.5 LTS (`Linux x86_64`) | SDK `10.0.115` / `Microsoft.AspNetCore.App 10.0.15` | `chromium-1248`, `firefox-1555` | `1,211` total, `0` failed, `0` skipped | `12` total, `0` failed, `0` skipped | `lexscholar-linux-x64-18bb714785752c11aa5ae6c6e771b0193a22446a.tar.gz` (`ea23a4e04f2e7bcdf19c85d63b536be4a438793afab5a2804747401fd883741f`) |
| `macos-arm64` ([job](https://github.com/thyvini/lexscholar/actions/runs/47259576660/job/144795419048)) | macOS 15.8.2 Build `24H232` (`Darwin arm64`) | SDK `10.0.115` / `Microsoft.AspNetCore.App 10.0.15` | `chromium-1248`, `firefox-1555` | `1,211` total, `0` failed, `0` skipped | `12` total, `0` failed, `0` skipped | `lexscholar-macos-arm64-18bb714785752c11aa5ae6c6e771b0193a22446a.tar.gz` (`d62f33eb91adaf0fcc1575fe639b34413eff9789106eb85cc42db2171c2b5417`) |

## Candidate verification run on `release/0.5.3` ([run 47377674213](https://github.com/thyvini/lexscholar/actions/runs/47377674213))

After `T011` (`3295c02`) and PR #221 (`60d5f6f78d92d56e69376a2d64f9a254d0ac07f2`) merged into `release/0.5.3`, push CI produced the verified candidate archives used for owner physical-machine smoke (**T009**):

- `linux-x64` ([job](https://github.com/thyvini/lexscholar/actions/runs/47377674213/job/145196979038)): `1,211` total, `0` failed, `0` skipped (`11m35s`), `lexscholar-linux-x64-60d5f6f78d92d56e69376a2d64f9a254d0ac07f2.tar.gz` (`0c62a2db02ad67831ac93f5b0383bcf5af3386da5047a2e340b8ee84c63886bb`).
- `macos-arm64` ([job](https://github.com/thyvini/lexscholar/actions/runs/47377674213/job/145196979556)): `macOS 15.8.2` Build `24H232` (`Darwin arm64`), `Microsoft.AspNetCore.App 10.0.15`, `1,211` total, `0` failed, `0` skipped (`21m13s`), `lexscholar-macos-arm64-60d5f6f78d92d56e69376a2d64f9a254d0ac07f2.tar.gz` (`7da4bd38b4ca1b2c542751997adf0b9063f11f63479be638b570dc13c3edf4c7`).
- `build-and-test` ([job](https://github.com/thyvini/lexscholar/actions/runs/47377674213/job/145210845274)): `SUCCESS`.

## Limitations

Hosted CI results cover only the tested configurations above (`Ubuntu 24.04.5 LTS x86_64` and `macOS 15.8.2 arm64` with Playwright Chromium `1248` and Firefox `1555`) and remain distinct from the owner's physical Apple Silicon Mac smoke check recorded in [t009-owner-smoke.md](t009-owner-smoke.md).
