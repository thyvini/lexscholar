# Evidence: F009 T001 — Pure Email Reading Domain Rules

- **Task**: `T001` (`$18f`)
- **Branch**: `feat/f009-email-domain` (against `release/0.10.0`)
- **Files**:
  - `src/LexScholar.Domain/EmailReading.fs` (+ `src/LexScholar.Domain/LexScholar.Domain.fsproj`)
  - `tests/LexScholar.Domain.Tests/EmailReadingDomainTests.fs` (+ `tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj`)

## What was delivered

Pure domain rules only — no I/O, expected failures as `Result`/closed unions:

- `GmailSendScope.value` (the literal `gmail.send` scope) + `hasSendScope` exact-token check.
- `RecipientEmail.create` (trimmed, `1..254`, exactly one `@`, non-empty local/domain,
  no whitespace/control, dotted domain with non-empty labels; `BlankRecipient` /
  `RecipientTooLong` / `InvalidRecipient`) and `maskRecipient`/`mask`
  (`first-char + "***@domain"`, one-char local → `"***@domain"`, never the full local part).
- `ReadingTimeOfDay.create` (strict `HH:MM`, `00..23`:`00..59`, no trimming) and
  `ReadingTimeZoneId.create` (trimmed `1..100` — `maximumLength = 100` — no controls;
  interior spaces such as `Eastern Standard Time` stay valid).
- `DeliveryStatus`/`DeliveryTrigger` with exact wire strings
  (`accepted|uncertain|failed`, `manual|scheduled`) and strict `ofWireString`.
- Closed `SendOutcome` + `SendOutcome.classify` / `SendOutcomeClassifier.classifySendOutcome`
  (research R4): 200+id → `accepted`; 200-no-id/blank-id, 408, 3xx, 5xx, transport
  ambiguity, out-of-range codes → `uncertain`/`gmail_ambiguous`; deterministic 4xx →
  `failed`/`gmail_rejected`, 401 → `failed`/`gmail_auth_expired`. No retry anywhere.
- `EmailReadingSchedule`/`EmailReadingDelivery` stored shapes, `ReadingSource`
  (+ `ReadingSourceProvenance.SavedSummary | PageText`), `ComposedReading`.
- Pure `Mime.buildMessage` + `base64UrlEncodeUtf8` (alias `base64UrlEncode`): CRLF
  `multipart/alternative` with injected sanitized boundary, `To: <recipient>` as the
  first header (defensively stripped of CR/LF/control/whitespace even for a directly
  constructed `RecipientEmail`), base64 `text/plain` and `text/html` parts wrapped at
  76 chars, subject = `Leitura LexScholar: <name>` with the project name
  CR/LF/control-stripped and capped at 80 chars (never splitting a surrogate pair),
  RFC 2047 `=?UTF-8?B?…?=` for non-ASCII subjects and literal ASCII subjects — long
  subjects are chunked on UTF-8 codepoint boundaries into encoded-words of at most
  75 chars (≤45 raw bytes each), joined by `\r\n ` folding — and
  `System.Net.WebUtility.HtmlEncode` on every dynamic HTML string (project name, source
  filenames, reading paragraphs split on blank lines, `\n` → `<br/>` after encoding).
  Note: `HtmlEncode` renders non-ASCII (`á`) as numeric entities (`&#225;`) — valid in the
  UTF-8 HTML part and asserted by the golden fixture.
- `ReadingPrompt.buildMessages`: PT-BR `(system, user)` pair — about 10–15 minutes /
  1.500–2.250 words as guidance, ground-only-in-sources, cite `[filename, p. N]`,
  explicit absent/ambiguous/conflicting-evidence statement, numbered sources with
  provenance labels.

## Verification

- **RED**: Tests were written first against a stub `EmailReading.fs` with correct
  signatures but placeholder behavior. Command:
  `dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj -c Release --filter-class '*EmailReadingDomainTests*'`
  Result: `total: 23, falhou: 21, concluído com êxito: 2` — meaningful failing
  assertions (not just a compile error); the 2 passes were the stored-shape and
  scope-literal fixtures the stub already satisfied literally.
- **Review-fix RED** (gpt-review P1s on PR #301): a new test with an 80-char accented
  Portuguese project name (`ç`, `ã`, `é`, `ó`) asserting every `=?UTF-8?B?…?=` token is
  ≤75 chars failed against the single-encoded-word implementation
  (`total: 25, falhou: 1, concluído com êxito: 24`); the missing `To` header was covered
  by updating the golden-header assertion.
- **GREEN**:
  - Command: `dotnet test --project tests/LexScholar.Domain.Tests/LexScholar.Domain.Tests.fsproj -c Release --filter-class '*EmailReadingDomainTests*'`
  - Result: `total: 25, falhou: 0, concluído com êxito: 25, ignorados: 0` — covers
    golden MIME output (fixed boundary, `To:` first header, exact decoded plain/HTML
    bodies), RFC 2047 folding (every encoded-word ≤75 chars, each chunk decodes to valid
    UTF-8 without U+FFFD, concatenated chunks decode back to the exact original subject),
    header injection via project name/boundary/reading, raw-HTML fixtures in every dynamic
    string, recipient masking/validation boundaries, strict time validation, wire
    strings, and every classifier branch.
  - Command: `dotnet build LexScholar.sln -c Release -warnaserror`
  - Result: `Compilação com êxito. 0 Aviso(s), 0 Erro(s)`.
- **Sensitivity**: the stub RED above is the sensitivity check — with placeholder
  implementations 21 of 23 tests failed on assertions; the restored implementation
  passes all 25. The review-fix RED (pre-fix folding failure) is recorded above.

## Not covered here (later tasks)

Gmail vault/PKCE (T002), SQLite/auth-file persistence (T003), Gmail HTTP clients
mapping responses onto `SendOutcome` (T004), send/schedule workflows and the
scheduler decision (T005), HTTP surface (T006). `Mime.buildMessage` sets `To` from
the validated recipient and intentionally sets no `From` (Gmail applies the
authenticated sender).
