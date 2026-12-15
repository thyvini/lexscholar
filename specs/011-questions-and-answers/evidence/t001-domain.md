# Evidence: F011 T001 — Pure Q&A Domain Rules

- **Task**: `T001` (`$182`)
- **Branch**: `feat/f011-qa-domain` (against `release/0.9.0`)
- **Files**:
  - `src/LexScholar.Domain/Questions.fs` (+ `src/LexScholar.Domain/LexScholar.Domain.fsproj`)
  - `tests/LexScholar.Domain.Tests/QuestionsDomainTests.fs` (+ `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`)

## Verification

- **RED**: Added `QuestionsDomainTests.fs` tagged `[<Trait("Task", "T001")>]` before implementing `Questions.fs`; `scripts/check.sh T001` failed as expected until domain rules were implemented.
- **GREEN**:
  - Command: `PATH=/tmp/opencode/dotnet:$PATH scripts/check.sh T001`
  - Result: `Tests: 83 total, 0 failed, 0 skipped.` (zero build warnings, zero errors; includes all new `QuestionsDomainTests` cases covering `QuestionText.create`, `QuestionQuery.extractTerms`, `EvidenceSelection.selectPassages`/`previewOf`, `QaCitation.contentUrl`, `QaPrompt.buildMessages`, and `QaResponseParser.parse` strict 1-based passage-index verification and fabricated-citation dropping).
- **CI**: Verified on PR against `release/0.9.0` (`linux-x64` + `macos-arm64` full suite + `gpt-review`).
