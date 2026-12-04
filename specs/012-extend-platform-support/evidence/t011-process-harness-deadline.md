# T011 — Raise `ProcessHarness` child deadline for macOS CI

- **Defect card:** Codecks `$16k` (Bugs deck, F012 / `$16j`).
- **Root cause:** Under `dotnet test --solution LexScholar.sln` on the 3-vCPU `macos-15` ARM64 runner, `LexScholar.Server.Tests` spawns cold `dotnet` child host processes concurrently with `LexScholar.Browser.Tests` (Chromium and Firefox). The 10-second `deadline` in `tests/LexScholar.Server.Tests/ProcessHarness.fs` was tight enough to intermittently time out during cold child startup before the child flushed its JSON handshake.
- **RED (observed CI failures at 10s deadline):**
  - PR #221 [run 47264473022](https://github.com/thyvini/lexscholar/actions/runs/47264473022): `macos-arm64` failed 8 of 1,211 tests, all `System.TimeoutException` at `ProcessHarness.fs:112` (`linux-x64` passed 1,211/1,211).
  - `release/0.5.3` push (`9e1cb50`) [run 47265106153](https://github.com/thyvini/lexscholar/actions/runs/47265106153): `macos-arm64` failed 3 of 1,211 tests, all `System.TimeoutException` at `ProcessHarness.fs:112` (`linux-x64` passed 1,211/1,211).
- **Change:** Raised `deadline` in `tests/LexScholar.Server.Tests/ProcessHarness.fs` from `10s` to `30s` (reused for `WaitForExit`, startup/shutdown/HTTP client timeouts) and raised the child stdin watchdog from `45s` to `90s`. The event-driven stdout handshake is unchanged: real startup or lock rejections still fail immediately with no sleeps, polling, or retries.
- **Local build:** `./scripts/check.sh` — `Build OK.` (Release, `-warnaserror`, zero warnings). Local machine lacks `Microsoft.AspNetCore.App 10.0.0` and Playwright browsers, so `LexScholar.Server.Tests` and `LexScholar.Browser.Tests` are verified in dual-lane CI.
- **GREEN (dual-lane CI):** Pending PR CI run (recorded on PR merge / T011 reconciliation).
