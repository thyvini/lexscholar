# T004 Evidence — Gmail send-only OAuth client and pure-F# MIME Gmail send client

## Scope delivered

- `src/LexScholar.Infrastructure/EmailOAuthClient.fs` — implements the T002
  `EmailReadingAccess.EmailOAuthClient` capability (`clientFor`): authorization-code
  exchange with PKCE `code_verifier`, silent refresh (retaining the old refresh token
  and the `gmail.send` scope when Google omits them), and best-effort revocation
  (`200` → `true`/`revocationConfirmed`, any failure → `false`). Only the exact
  `https://www.googleapis.com/auth/gmail.send` scope is accepted
  (`GmailSendScope.hasSendScope` + token validation); Docs/Drive-only scopes are
  rejected. Mirrors proven F007 hygiene (redirects off, 1 MB response cap, 30 s
  linked timeout, caller-cancellation re-raise, `invalid_grant -> InvalidGrant`,
  4xx -> `Rejected`, 5xx/transport/oversized -> `Unreachable`) with zero logging of
  tokens/secrets/addresses and no shared state with `GoogleOAuthClient`.
- `src/LexScholar.Infrastructure/GmailSendClient.fs` — exactly one
  `POST https://gmail.googleapis.com/gmail/v1/users/me/messages/send` per call
  (`Authorization: Bearer <accessToken>`, `{"raw":"<base64url>"}`), redirects off,
  1 MB cap, 30 s timeout, no retry loop on any branch. MIME composition delegates to
  the canonical pure Domain builder (`Mime.buildMessage` /
  `Mime.base64UrlEncodeUtf8`, T001) via `buildMessage`/`buildRawMessage`/`sendReading`,
  each accepting and passing `recipient: RecipientEmail` through to
  `Mime.buildMessage` (PR #301, after rebase onto `release/0.10.0`), so the decoded
  raw MIME carries `To: <recipient>` and no `From` is set (Gmail applies the
  authenticated sender). RFC 2822/2045 `multipart/alternative` framing, RFC 2047
  UTF-8 subjects, CRLF header sanitization, strict `WebUtility.HtmlEncode` escaping,
  and base64url-without-padding have a single source of truth (no duplicated
  composer to drift).
- Outcome classification (research R4/A3): 2xx + parseable `id` →
  `GmailSendOutcome.Sent` (Domain `AcceptedResponse`); deterministic 4xx
  (`400`/`401`/`403`/`404`/`409`/`422`/`429`/…) → `DefiniteFailure statusCode`
  (Domain `CertainRejection`, preserving 401-vs-403-vs-429); caller cancellation
  before dispatch → `CancelledBeforeSend` (definitely not sent, zero requests, maps
  to `None` — no delivery row); timeout/cancellation after dispatch,
  `HttpRequestException`/dropped connection, `5xx`, `3xx`, `408`, oversized or
  malformed/unparseable 2xx → `Uncertain` (Domain `Ambiguous`, never auto-retried).
  `toSendOutcome` maps the closed client outcome onto Domain `SendOutcome` for the
  T005 classifier. Zero logging of tokens, recipients, reading content, or error bodies.
- Registered both files in `LexScholar.Infrastructure.fsproj` (dependency order,
  after `GoogleDocsClient.fs`); `tests/.../EmailClientsTests.fs`
  (`Trait("Task", "T004")`) registered in the Infrastructure tests project.

## RED

```
timeout 60 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class '*EmailClientsTests*'
```

Result before implementation: compile failure — `EmailOAuthClient` / `GmailSendClient`
not defined (the new modules did not exist yet). Two assertion bugs found during the
first GREEN iteration were fixed in the implementation/tests (private F# record did
not serialize to `{"raw":...}` — switched to `JsonObject`; `WebUtility.HtmlEncode`
entity-encodes PT-BR accents in the HTML part).

Post-rebase RED (onto `release/0.10.0`, which includes PR #301 adding
`recipient: RecipientEmail` to `Mime.buildMessage`): building the Infrastructure
tests failed at `GmailSendClient.fs` with FS0001 — expected `RecipientEmail`
where the old `buildMessage` passed the project-name `string` — because the
client composition had not yet threaded the recipient through. After threading
it, the filtered run was 5/6: the MIME test still expected a lowercase
`=?utf-8?B?` single encoded-word subject, while PR #301's builder emits
`=?UTF-8?B?` encoded-words chunked at <=75 chars; the test assertion was
updated to decode the chunked words (no production behaviour change).

## GREEN

Original implementation run:

```
timeout 60 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class '*EmailClientsTests*'
# total: 6, passed: 6, failed: 0

timeout 60 dotnet test --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release
# total: 229, passed: 229, failed: 0

dotnet build LexScholar.sln -c Release -warnaserror
# Compilação com êxito: 0 Aviso(s), 0 Erro(s) (2m58s)
```

Post-rebase verification (recipient threaded through
`buildMessage`/`buildRawMessage`/`sendReading`, `To: <recipient>` asserted in
the decoded raw MIME, T004 ticked in `tasks.md`):

```
dotnet build tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release -m:1
# Compilação com êxito: 0 Aviso(s), 0 Erro(s)

timeout 60 dotnet test --no-build --project tests/LexScholar.Infrastructure.Tests/LexScholar.Infrastructure.Tests.fsproj -c Release --filter-class '*EmailClientsTests*'
# total: 6, passed: 6, failed: 0, skipped: 0

dotnet build LexScholar.sln -c Release -warnaserror -m:1
# Compilação com êxito: 0 Aviso(s), 0 Erro(s) (4m02s)
```

Sensitivity check: temporarily dropping the `gmail.send` scope validation in
`EmailOAuthClient` (uncommitted mutation) made the scope test fail (wrong-scope
tokens accepted, 5 passed / 1 failed); the mutation was reverted and the filtered
suite re-ran GREEN (6/6).

Coverage: OAuth exchange (PKCE `code_verifier` in the form body, token endpoint,
wrong-scope and missing-refresh-token rejection), silent refresh (retained refresh
token + fallback `gmail.send` scope), `invalid_grant` mapping, network/5xx →
`Unreachable`, revocation `200`→true / `503`+network→false; MIME (`To: <recipient>`
present in both `buildMessage` output and the decoded base64url `raw`, UTF-8 PT-BR
subject via RFC 2047 `=?UTF-8?B?` encoded-words chunked at <=75 chars per PR #301,
`multipart/alternative` plain+html parts, strict escaping of
`<script>`/`&`/`"`/`'` in the HTML part while the plain part stays literal, CRLF
header-injection prevention, base64url without padding round-trip); Gmail send
(`200`+`id` → Sent with Bearer header and single request, `400`/`401`/`403`/`429` →
definite failure, `500`/`503`/`302`/`408`/malformed-200/no-id/blank-id/timeout-after-
dispatch/dropped-connection/oversized-200 → Uncertain — every ambiguous case asserts
request count == 1, proving zero retries; pre-cancelled token → CancelledBeforeSend
with zero requests).

## Limitations

- Fake-handler tests only; no real Gmail/Google account or mailbox was accessed.
- MIME golden behaviour is owned by T001 Domain tests; T004 re-verifies it through
  the Gmail client composition boundary (escaping, injection, encoding).
- Production handler composition (`EmailHttpHandler`) is T006; `createHandler`
  mirrors the F007 no-redirect handler for the eventual edge wiring.
