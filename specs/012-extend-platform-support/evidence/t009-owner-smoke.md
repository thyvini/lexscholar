# T009 — Owner physical Apple Silicon Mac smoke

- **Date:** 2026-12-04
- **Performer:** Repository owner (physical Apple Silicon Mac; distinct from hosted CI in [T008](t008-dual-lane-ci.md))
- **Candidate revision:** `60d5f6f78d92d56e69376a2d64f9a254d0ac07f2` (`release/0.5.3`, dual-lane CI [run 47377674213](https://github.com/thyvini/lexscholar/actions/runs/47377674213))
- **Candidate archive:** `lexscholar-macos-arm64-60d5f6f78d92d56e69376a2d64f9a254d0ac07f2.tar.gz` (artifact `lexscholar-candidate-macos-arm64`, SHA-256 `7da4bd38b4ca1b2c542751997adf0b9063f11f63479be638b570dc13c3edf4c7`)
- **Fixture PDF:** `tests/Fixtures/valid.pdf` (SHA-256 `0fcd00dc1ad92711575dfde326cda6c56b8fd83b0a01462cab6bfd012dcbe93b`)

## Physical machine environment

- **Operating system & architecture:** macOS `26.6.2` (`ARM64` / Apple Silicon)
- **Runtime:** `.NET 10` (native Apple Silicon ASP.NET Core 10 runtime)
- **Browsers:** Latest Firefox and Chromium/Chrome installed on macOS at the time of testing (2026-12-04)

## Procedure and result

The owner downloaded and extracted the `60d5f6f` macOS ARM64 candidate archive outside any repository checkout and executed the [quickstart](../quickstart.md) scenarios 1–3 with a disposable workspace:

1. **Create, import, and open:** Launched `dotnet LexScholar.Server.dll` from the extracted publish directory, opened the local web workspace, created a project, imported and associated the fixture PDF, and opened the summary-first view and original PDF.
2. **Single-owner contention and restart:** Verified second-instance refusal against the same data directory, stopped the owner cleanly, and restarted against the same directory with the project and PDF intact.
3. **Export, library deletion, and restart:** Exported the library ZIP outside the workspace, confirmed permanent library deletion, restarted, and verified the deleted material did not reappear while the export remained intact.

**Outcome:** Owner attested all scenarios passed cleanly on both browsers with no errors or workarounds.

## Limitations and owner-accepted granularity

- **Exact minor/patch version strings not logged:** The owner intentionally did not record exact `.NET 10` patch or browser minor version numbers (nor separate inline-viewer vs. download notes for **Abrir PDF**), explicitly deciding that researchers should not be asked to inspect minor browser versions. Hosted CI [run 47377674213](https://github.com/thyvini/lexscholar/actions/runs/47377674213) separately records exact tested versions (`macOS 15.8.2` `arm64`, `Microsoft.AspNetCore.App 10.0.15`, Playwright `chromium-1248` and `firefox-1555`).
- **Scope boundary:** This record establishes physical Apple Silicon validation on `macOS 26.6.2` (`ARM64`) for the `60d5f6f` candidate. It is not a minimum-version promise or a claim of verification on untested OS versions, Intel Macs, or Windows.
