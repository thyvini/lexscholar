# T005 — partial Linux deletion safety

- Linux-only sensitivity: `LOG=/tmp/opencode/f012-unlink-sensitivity.log scripts/check.sh T005` — 65 tests, 1 failed, 0 skipped when unlink used the absolute pathname instead of the opened directory; the replacement-directory regression detected it.
- Linux-only sensitivity: `LOG=/tmp/opencode/f012-sync-sensitivity.log scripts/check.sh T005` — 65 tests, 1 failed, 0 skipped when sync reopened the unavailable pathname instead of using the opened directory.
- Reimport sensitivity: `LOG=/tmp/opencode/f012-reimport-sensitivity.log scripts/check.sh T015` — 15 tests, 2 failed, 0 skipped after deliberate post-deletion corruption of the fresh original. The temporary mutation was removed.
- GREEN: `LOG=/tmp/opencode/f012-linux-final.log scripts/check.sh T005 T013 T015` — warning-free build, 130 tests passed, 0 skipped. Includes existing failure, retry and reimport coverage.
- Darwin candidate Linux regression: `dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-trait 'Task=T005' --filter-trait 'Task=T013' --filter-trait 'Task=T015'` — 42 passed, 0 failed, 0 skipped (`LexScholar.Server.Tests` was skipped locally because `Microsoft.AspNetCore.App 10.0.0` is absent on this host; covered by CI).
- Native candidate verification ([PR #204](https://github.com/thyvini/lexscholar/pull/204), [run 47242273501](https://github.com/thyvini/lexscholar/actions/runs/47242273501/job/144735846523) on `macos-15` ARM64, macOS `15.8.2` `24H232`, Darwin `24.6.0` `arm64`, head `b40f0be` testing `feat/f012-darwin-deletion` @ `2eb428a`):
  - Verified SDK flags: `O_DIRECTORY=100000 O_CLOEXEC=1000000 O_NOFOLLOW=100`.
  - Sensitivity checks: `unlink` mutation failed `removal stays anchored when the originals pathname is replaced` (5 total, 1 failed, 0 skipped); `sync` mutation failed `sync uses the opened directory when its pathname disappears` (5 total, 1 failed, 0 skipped).
  - Unmutated native tests (`Task=T005`, `Task=T013`, `Task=T015`): `LexScholar.Infrastructure.Tests` 42 passed, 0 failed, 0 skipped; `LexScholar.Server.Tests` 68 passed, 0 failed, 0 skipped.
- Full-suite CI: pending PR #203 head.

These checks do not establish protection against substitution of the same key inside the opened directory. Linux and `macos-15` ARM64 T005 candidate deletion checks passed; cross-slice recovery (T006), dual-lane CI (T008), and physical Apple Silicon owner smoke (T009) remain open.
