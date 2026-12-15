# Data Model: Self-Contained Email Readings (F009)

**Feature**: [spec.md](spec.md) · **Plan**: [plan.md](plan.md) · **Date**: 2026-12-15

## 1. Domain Types (`src/LexScholar.Domain/EmailReading.fs`, T001)

Pure types/rules only — no I/O, no exceptions for expected failures (smart constructors returning `Result`).

- **`GmailSendScope`**: literal `"https://www.googleapis.com/auth/gmail.send"` (the only scope F009 ever requests or accepts in a stored token).
- **`RecipientEmail`** (smart constructor `RecipientEmail.create : string -> Result<RecipientEmail, RecipientValidationError>`):
  - `Value: string` — trimmed, `1..254` chars, exactly one `@`, non-empty local/domain parts, no whitespace/control/CR/LF, domain contains a `.` with non-empty labels.
  - `RecipientValidationError`: `BlankRecipient | RecipientTooLong | InvalidRecipient`.
  - `maskRecipient (value: string) : string` — `first-char-of-local + "***@" + domain` (local length 1 → `"***@domain"`); total output never contains the full local part.
- **`ReadingTimeOfDay`** (`create`: strict `HH:MM`, two digits each, `00..23`:`00..59`; error `InvalidTimeOfDay`); **`ReadingTimeZoneId`** (`create`: trimmed, `1..100`, no control/CR/LF; resolution against OS zones happens in Application/Infrastructure).
- **`[<RequireQualifiedAccess>] DeliveryStatus`**: `Accepted | Uncertain | Failed` — serialized exactly `"accepted" | "uncertain" | "failed"`.
- **`[<RequireQualifiedAccess>] DeliveryTrigger`**: `Manual | Scheduled` — `"manual" | "scheduled"`.
- **`[<RequireQualifiedAccess>] SendOutcome`** (closed input to the classifier): `AcceptedResponse of messageId: string option | CertainRejection of statusCode: int | Ambiguous` — `classifySendOutcome : SendOutcome -> DeliveryStatus * string option` (status + sanitized error code). Rules per research R4: 200+id→Accepted; 200-no-id/5xx/3xx/transport/timeout/oversized→Uncertain; deterministic 4xx→Failed.
- **`EmailReadingSchedule`** (stored shape):
  - `ProjectId: Guid`
  - `Enabled: bool`
  - `TimeOfDay: string` (`HH:MM`) / `TimeZoneId: string`
  - `RecurringAiConsentUtc: DateTimeOffset option`
  - `RecurringAiProviderLabel: string option`, `RecurringAiServiceHost: string option`, `RecurringAiModel: string option` (consent snapshot; all-or-none with the timestamp; `None` for loopback AI)
  - `LastFiredLocalDate: string option` (`yyyy-MM-dd` in `TimeZoneId`, or `None`)
  - `LastSkipReason: string option` — sanitized skip reason (`"email_not_connected" | "ai_not_configured" | "consent_changed" | "no_sources"`), or `None` when the last fire succeeded or no fire has been skipped; persisted so it surfaces in the schedule UI
  - `CreatedUtc: DateTimeOffset`, `UpdatedUtc: DateTimeOffset`
- **`EmailReadingDelivery`** (stored shape):
  - `Id: Guid`, `ProjectId: Guid`
  - `Status: DeliveryStatus`, `Trigger: DeliveryTrigger`
  - `AttemptedUtc: DateTimeOffset`
  - `RecipientMasked: string` (output of `maskRecipient` at send time — full address is never copied into SQLite)
  - `SourceDocumentCount: int` (`>= 0`)
  - `ProviderLabel: string option`, `ServiceHost: string option`, `Model: string option` (AI provenance snapshot; `None` only if a certain rejection occurred before any AI call in a directly-invoked workflow — Gmail-submission deliveries always carry the snapshot used)
  - `GmailMessageId: string option` (`Some` only for `Accepted` with a returned ID)
  - `ErrorCode: string option` (sanitized code only, e.g. `"gmail_rejected"`, `"gmail_ambiguous"`, `"gmail_auth_expired"` — never a provider body)
- **`ReadingSource`**: `{ DocumentId: Guid; FileName: string; Text: string; Provenance: SavedSummary | PageText }` (transient; `Text` bounded by the Application budget — never persisted by F009).
- **`ComposedReading`** (transient): `{ BodyText: string; SourceCount: int }`.
- **`Mime`** (pure builder in the same file): `buildMessage (boundary: string) (subjectProjectName: string) (readingBodyText: string) (sources: ReadingSource list) : string` and `base64UrlEncodeUtf8 : string -> string` — see research R2 for encoding/header/HTML rules.
- **`ReadingPrompt.buildMessages (sources: ReadingSource list) : (string * string) list`** — PT-BR grounding prompt in the same `(role, content)` shape as F011 `QaPrompt.buildMessages` (mapped to `Summarize.ChatMessage` by the Server composition calling `ChatCompletions.complete`); word target 1,500–2,250 is prompt guidance, response validation is non-empty + bounded length only.

## 2. SQLite Schema (`workspace.sqlite` — migration `20261215000000_EmailReadings`)

New migration: `src/LexScholar.Infrastructure/Migrations/EmailReadings.fs`. Rows + model config in `src/LexScholar.Infrastructure/WorkspaceDb.fs`; EF snapshot updated at **`src/LexScholar.Infrastructure/Migrations/WorkspaceDbModelSnapshot.fs`** (exact path, per tasks T003). Both tables: `ProjectId` FK → `ResearchProjects(Id) ON DELETE CASCADE` (project removal cascades schedules + deliveries, FR-011). **No table stores email body, reading text, PDF text, full recipient, or any OAuth secret/token.** Both tables and the auth file are excluded from `LibraryExport` ZIP archives (no export code/schema change; T010 asserts absence).

### `EmailReadingSchedules` (at most one row per project)

| Column | SQLite type | Constraints | Notes |
|---|---|---|---|
| `ProjectId` | `TEXT` | NOT NULL, **PK**, FK→`ResearchProjects(Id) ON DELETE CASCADE` | Canonical UUID `D` format |
| `Enabled` | `INTEGER` | NOT NULL | 0/1 |
| `TimeOfDay` | `TEXT` | NOT NULL | Strict `HH:MM` (Domain-validated) |
| `TimeZoneId` | `TEXT` | NOT NULL | OS zone ID string, `1..100` |
| `RecurringAiConsentUtc` | `TEXT` | NULL | Round-trip UTC ISO-8601; NULL for loopback AI or when disabled-without-consent never enabled |
| `RecurringAiProviderLabel` | `TEXT` | NULL | Consent snapshot (all-or-none with host/model/consent time) |
| `RecurringAiServiceHost` | `TEXT` | NULL | Consent snapshot |
| `RecurringAiModel` | `TEXT` | NULL | Consent snapshot |
| `LastFiredLocalDate` | `TEXT` | NULL | `yyyy-MM-dd` local date in `TimeZoneId`; claimed before firing (R5) |
| `LastSkipReason` | `TEXT` | NULL | Sanitized skip reason: `"email_not_connected" \| "ai_not_configured" \| "consent_changed" \| "no_sources"`; NULL when the last fire succeeded or none skipped |
| `CreatedUtc` | `TEXT` | NOT NULL | Round-trip UTC ISO-8601 |
| `UpdatedUtc` | `TEXT` | NOT NULL | Round-trip UTC ISO-8601 |

### `EmailReadingDeliveries`

| Column | SQLite type | Constraints | Notes |
|---|---|---|---|
| `Id` | `TEXT` | NOT NULL, **PK** | Canonical UUID `D` format |
| `ProjectId` | `TEXT` | NOT NULL, FK→`ResearchProjects(Id) ON DELETE CASCADE` | Owning project |
| `Status` | `TEXT` | NOT NULL | `"accepted" \| "uncertain" \| "failed"` |
| `Trigger` | `TEXT` | NOT NULL | `"manual" \| "scheduled"` |
| `AttemptedUtc` | `TEXT` | NOT NULL | Round-trip UTC ISO-8601 |
| `RecipientMasked` | `TEXT` | NOT NULL | `maskRecipient` output only |
| `SourceDocumentCount` | `INTEGER` | NOT NULL | `>= 0` |
| `ProviderLabel` | `TEXT` | NULL | AI provenance snapshot |
| `ServiceHost` | `TEXT` | NULL | AI provenance snapshot |
| `Model` | `TEXT` | NULL | AI provenance snapshot |
| `GmailMessageId` | `TEXT` | NULL | Only when Gmail returned an ID (`Accepted`) |
| `ErrorCode` | `TEXT` | NULL | Sanitized code only; never provider body text |

**Indexes**: `IX_EmailReadingDeliveries_ProjectId_AttemptedUtc_Id` on `(ProjectId, AttemptedUtc, Id)` (history ordering `AttemptedUtc DESC, Id ASC`). No index on schedules (PK lookup + full enabled scan per tick is trivially small for a single researcher).

## 3. Owner-Only Credential File (`<DataDirectory>/email-reading-auth.json`)

Mode `0600` (`UnixFileMode.UserRead ||| UserWrite`), atomic temp+fsync+`File.Move` (cloned from `GoogleDocsAuthStore.fs`/`SummaryProviderStore.fs` via new `Infrastructure/EmailReadingAuthStore.fs` — **separate file, separate store functions**; F007/F013 files are never read or written by F009). Excluded from `LibraryExport`. Malformed/invalid files are deleted and treated as unconfigured; stale `email-reading-auth.json.*.tmp` cleaned on read/delete (existing cleanup patterns).

```json
{
  "version": 1,
  "clientId": "1234567890-abc.apps.googleusercontent.com",
  "clientSecret": "GOCSPX-...",
  "recipientEmail": "pesquisador@exemplo.org",
  "tokens": {
    "accessToken": "ya29....",
    "refreshToken": "1//0g...",
    "expiresAtUtc": "2026-12-15T18:00:00.0000000Z",
    "scope": "https://www.googleapis.com/auth/gmail.send"
  }
}
```

### Field rules

- `version`: integer, MUST equal `1`.
- `clientId`: required, trimmed, `1..256`, no controls/whitespace (F007 rules cloned). Case-sensitive identity: same ID + blank secret retains secret; different ID requires a secret and clears `tokens`.
- `clientSecret`: required on first save / on client change, `1..512`, no controls/whitespace. Never returned by any API.
- `recipientEmail`: required, Domain `RecipientEmail`-validated full address. Returned by APIs **only** as `maskRecipient` output. Changing it never clears `tokens`.
- `tokens`: optional object (`null`/omitted before connect or after `invalid_grant` clears stale tokens while keeping client+recipient):
  - `accessToken`/`refreshToken`: required non-empty, `<= 8192`, no controls.
  - `expiresAtUtc`: required UTC ISO-8601 `DateTimeOffset`.
  - `scope`: required string containing the exact token `https://www.googleapis.com/auth/gmail.send` (a tokens object scoped only to Docs/Drive is rejected as not-connected).

## 4. State Transitions

### Gmail connection lifecycle (workspace-global, mirrors F007 shape for a *different* file/scope)

1. **Unconfigured** (no file) → `PUT /api/email/client` → **ClientConfigured/Disconnected** (`tokens = null`). Same-`clientId` save keeps tokens; new `clientId` clears tokens + cancels in-flight sends.
2. **ClientConfigured** → `POST /api/email/connect` → in-memory `PendingAuth` (`state`, PKCE verifier, `redirectUri` from `context.Connection.LocalPort`, 10-min TTL) → 302 to Google consent (`gmail.send` only).
3. **PendingAuth** → `GET /api/email/callback`: `error=access_denied` → consume, 302 `/?email=denied`, save nothing; valid `code`+`state` → exchange, verify `gmail.send` scope + refresh token present → save tokens → **Connected**, 302 `/?email=connected`; invalid/expired state or exchange failure → consume/ignore, 302 `/?email=failed`.
4. **Connected** → send: if `expiresAtUtc <= now + 5 min`, silently refresh *before* submission; `invalid_grant` on refresh clears `tokens` (keeps client+recipient) → `401 email_auth_expired`, no submission attempted.
5. **Any state** → `DELETE /api/email/connection`: cancel in-flight sends, best-effort revoke refresh token, **delete `email-reading-auth.json`**, disable **all** schedules (`Enabled := 0`, consent snapshots cleared, `LastFiredLocalDate` retained) → **Unconfigured**, responding `200 { revocationConfirmed: boolean, disabledSchedules: integer }` (mirroring F007 `DELETE /api/google/connection`; when `revocationConfirmed = false` the UI shows manual-revocation guidance). Delivery metadata rows are retained (inspectable/deletable per project); nothing is exported.

### Schedule lifecycle (per project)

1. **No row** → `PUT .../schedule` (enabled) → validate time/zone; `409 email_not_connected` applies only when `enabled: true` (disabling/editing while disconnected is allowed); cloud AI + no `confirmRecurringAi` → `409 confirmation_required` (nothing persisted); with consent (cloud) or loopback → upsert row with snapshot (cloud) / null snapshot (loopback), `LastFiredLocalDate = null`. **Existing enabled row** → `PUT` keeping `enabled: true` retains the consent snapshot iff label/host/model still match the current provider (no re-confirmation on time/zone-only edits); a mismatched snapshot requires fresh `confirmRecurringAi`. `enabled: false` never requires a provider or consent and clears the snapshot.
2. **Enabled** → scheduler tick where local date ≠ `LastFiredLocalDate` and local time ≥ `TimeOfDay` (today only) → claim date → fire (research R5) → at most one delivery per local date; a skipped fire persists its sanitized reason in `LastSkipReason` (surfaced in the UI), and a successful fire clears it to null.
3. **Enabled** → `PUT .../schedule` with `enabled=false` → row kept, `Enabled := 0`, consent snapshot cleared. `DELETE .../schedule` → row deleted (idempotent 204).
4. **Project removed** → FK cascade deletes schedule + deliveries.

### Delivery lifecycle

`attempt → classifySendOutcome → Accepted | Uncertain | Failed (terminal)`. No status ever transitions after recording; a retry is a **new** delivery row from a new explicit action (FR-008). History deletion removes exactly one row.
