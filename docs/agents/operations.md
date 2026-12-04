# Conductor operations ($16e)

`scripts/watchdog.py` is a Python 3 standard-library, Linux, **one-shot**
observer. `scripts/notify.py` owns its controlled ntfy adapter. No framework,
daemon, shared OpenCode configuration or application behavior changes.

## Set up durable assignments

Run from the tooling checkout. Keep operational state and credentials outside
Git, backed up locally. Do not put research, messages, raw commands, logs or
secrets into assignment prose. Use the seven existing team cards; do not create
replacement cards. Only Conductor owns assignments; workers report checkpoints
to Conductor, rather than independently editing this file.

```sh
mkdir -p "$HOME/.local/state/lexscholar-team"
chmod 700 "$HOME/.local/state/lexscholar-team"
python3 -B scripts/watchdog.py --state "$HOME/.local/state/lexscholar-team/state.json" show
```

Create an owner-only `assignment.json` in that already-private directory, then
set its mode to 600 before using it. OpenCode shell calls run in separate
processes: a standalone `umask` or shell variable assignment does not affect
later tool calls. Pass the full state path in each watchdog invocation.
For the pre-dispatch reservation and actual child-session handoff see
`docs/agents/team.md` ("Writer handoff"). Example (replace the
session/path/checkpoint with the actual assignment; timestamps are Unix seconds):

```json
{
  "card": "$16e",
  "task": "Deliver team watchdog",
  "role": "developer",
  "session": "ses_REPLACE",
  "worktree": "/home/USER/.local/share/opencode/worktree/PROJECT/ls053-watchdog",
  "branch": "chore/team-watchdog",
  "pr": null,
  "dependencies": [],
  "decisions": ["Tooling-only plan approved"],
  "state": "working",
  "progress": "Writing offline tests",
  "checkpoint": 1795668000,
  "blockers": [],
  "attempts": 0,
  "wait": null,
  "alert_epoch": 0
}
```

```sh
python3 -B scripts/watchdog.py --state "$HOME/.local/state/lexscholar-team/state.json" put --revision 0 \
  --assignment "$HOME/.local/state/lexscholar-team/assignment.json"
python3 -B scripts/watchdog.py --state "$HOME/.local/state/lexscholar-team/state.json" check
```

For each subsequent update, first `show`, then supply its current `revision`
and a **complete** assignment. Stale writes fail. `flock` serializes all updates
and checks; same-directory replace plus file/directory fsync makes state durable.
The lock file must not be removed while any invocation is running. State files
are 0600. Assignment revision changes only on assignment writes, not observations.
Do not manually edit state while an invocation is active.

`dependencies` names existing card keys (register prerequisites first); cycles
are rejected. Each unfinished assignment uniquely owns its session, canonical
worktree and branch. `state` is `working`, `blocked` or `done`. `attempts` counts
owner-approved writer recovery attempts; it is not a heartbeat. Set `pr` to the
PR number when opened. Decisions and blockers persist across invocations.

## Observe and recover safely

The installed OpenCode **v2.4.2** was checked against the official
[V2 API](https://opencode.ai/docs/api) and the installed `/openapi.json`.
Only these targeted GETs are used, via `opencode api` (native discovery/auth):

- `/api/session/{sessionID}`: unwrap `data` and report an explicit failed outcome
  if present; missing outcome is unknown, not a successful outcome.
- `/api/session/{sessionID}/permission`: pending native permission count.
- `/api/session/{sessionID}/form`: pending native question count.

No session listing, message/history/log reading, auth dump, global permission
listing or execution mutation. Permissions/forms are observed, never answered
or approved. Each targeted read makes at most two immediate attempts; successful
signals are retained if another read fails. Each subprocess is limited to 10
seconds (at most 60 seconds per assignment). Output and
errors from OpenCode stay captured and are not relayed to ntfy.

Classification prioritizes native permission, question, explicit failed outcome,
then read failure, recorded blocker, expected wait and checkpoint. When none
applies, execution status is unknown and classified `status_unknown`,
not healthy. `busy: null` means unknown; session metadata timestamps do not
establish current activity. A checkpoint expiry is **not** a failed session.
The distinct `observation_unavailable` incident means a native read failed,
so notification deduplication does not suppress it after `status_unknown`.
Read-failure incidents use a new dedup identity to avoid suppression by old
ledger entries. Upgrading can therefore send one additional read-failure alert
for an already reported incident; existing ledger entries remain intact.
An expected wait is a recorded expectation, not proof of an active command.
The v2.4.2 `/api/session/active` reports running agents in its server process,
not detached processes; this watchdog does not query it or infer writer safety
from absence. Even native idle is not proof of task completion or permission to
replace a writer.
Success never marks the assignment done automatically. There is no portable
native CI/command/external-wait inference: declare a bounded wait explicitly:

```json
{"kind": "ci", "until": 1795668600}
```

`kind` can also be `command` or `external`. Until that time the result is
`expected_wait`; afterwards `wait_expired`, distinct from failure. Independent
assignments are still inspected when another assignment is blocked, awaiting a
dependency or has invalid notifier configuration.

Recovery is deliberately bounded and read-only: retry observation once, then
ask Conductor. **Never automatically resume, interrupt, fork, replace or
reassign a writer.** On failure/expiry, inspect the existing targeted session.
If replacement is necessary, the owner first confirms old tools/processes have
stopped (idle alone is insufficient), reconciles uncommitted changes and records
the fencing decision, marks the old assignment `done`, then assigns the new
session with incremented `attempts`. Stop after two unsuccessful writer recovery
attempts and ask the owner; the watchdog itself makes zero writer attempts.
This is a human fencing protocol, not an OpenCode distributed execution lease.

## Time-boxed native trigger (no new service)

Prefer the existing native session completion/permission/form notifications for
immediate attention. Add an explicit **one-shot** native automation at the next
checkpoint so silence is noticed too. With the automation connector available,
Conductor requests the directly exposed `automation_create` tool (Code Mode
is denied in this project's configuration):

```js
{
  name: "LexScholar checkpoint (one shot)",
  trigger: {type: "at", at: "in 10 minutes"},
  action: {
    type: "shell",
    command: "cd /ABSOLUTE/TOOLING/CHECKOUT && python3 -B scripts/watchdog.py --state /ABSOLUTE/PRIVATE/state.json check"
  }
}
```

Replace the three absolute paths before submitting; quote shell paths if needed.
Use `--notify-config /ABSOLUTE/PRIVATE/ntfy.json` only after the setup below.
Save the returned automation ID in Conductor's durable decisions. Arm the next
one-shot only after reconciling this checkpoint; cancel obsolete IDs with
`automation_delete` with the ID. Check the complete payload and use only this
documented one-shot action. Do not create an unbounded repeating
job or run a permanent shell loop. No automation was installed by this change.
Without the connector, run the one-shot command manually at the declared
checkpoint and report scheduling as **unconfigured**, not monitored.

## Private ntfy opt-in

No default destination exists. With no `--notify-config`, actionable results
report `notification: unconfigured`, with **no delivery claim and no dedup
marker**. Setup must be explicitly authorized by the owner:

1. Choose an owner-approved HTTPS ntfy server and one dedicated topic. Configure
   server-side ACLs to deny anonymous read/write and grant only intended accounts
   publish/subscribe. A hard-to-guess public topic is **not** private.
2. Create a restricted publish token and subscribe the owner's device using its
   authenticated account. Verify anonymous read/write are denied using the
   server's admin controls. The script cannot prove server-side privacy.
3. Outside every Git checkout, create a private directory and 0600 `ntfy.json`
   with the following shape; fill secrets locally, never in chat or arguments:

   ```json
   {
     "url": "https://YOUR-APPROVED-SERVER/YOUR-PRIVATE-TOPIC",
     "token": "YOUR_RESTRICTED_PUBLISH_TOKEN",
     "private_topic_confirmed": true
   }
   ```

4. Run `check --notify-config /absolute/private/ntfy.json` with an actual
   actionable assignment. This is the first possible external send. Confirm on
   the subscribed device. `delivered` means HTTP 2xx acknowledgement, not that a
   person read it. Do not run this step without explicit destination approval.

The adapter requires owner-only regular credentials outside Git, authenticated
HTTPS, exactly one topic URL, no URL credentials/query/fragment, verified TLS,
no redirects or environment proxies and a 10-second network timeout. There is
no arbitrary destination/message CLI. It sends only allowlisted kind,
fixed question/recommendation/impact, card code and PR number. Assignment prose,
paths, native prompts, raw errors and research never enter the payload.

Dedup identity is card + session + `alert_epoch` + kind. The private state records
`send_uncertain` **before** network I/O. Timeout, crash or ambiguous send is never
automatically retried; repeated invocations do not duplicate that incident.
`delivered` is persisted only after acknowledgement. Inspect the topic locally
after uncertainty. If a deliberate resend/new incident is warranted, Conductor
records the decision and increments `alert_epoch` via `put`; this may duplicate
an earlier uncertain send and must be an explicit choice. Do not delete the
alerts ledger. Invalid config reports `configuration_error`, never delivered.

## ChatGPT usage-limit fallback

This is not a 5% warning. OpenCode's usage-limits endpoint returned `data:
null` on the installed service. Two owner-identified prior failure sessions
contained the exact structured Responses error code
`subscription_sharing_usage_limit_exceeded`. [OpenAI's recovery guidance](https://developers.openai.com/siwc/token-sharing-open-source/errors-and-recovery)
identifies this as a usage limit which can be app-specific; it does not prove
the whole plan is empty, identify a remaining percentage, or provide a reset.

The opt-in one-shot check reads **only the latest assistant message** of each
non-done assigned session and projects its OpenAI provider and exact JSON error
code; it does not save or send the message, response body, or provider prose.
Other errors, including a generic 429, are not usage-limit signals. A later
assistant message can hide an earlier failure before a check runs; unassigned
and done sessions are not monitored. No scheduler is installed by these steps.

1. Choose an owner-approved SMTP-over-TLS service and explicitly confirm exactly
   one recipient. Create a send-only SMTP credential, if the provider supports
   that restriction; no mailbox read access is needed. Outside all Git checkouts,
   create a private 0700 directory and an owner-only 0600 `mail.json` containing:

   ```json
   {
     "host": "smtp.example.org",
     "port": 465,
     "username": "FILL_LOCALLY",
     "password": "FILL_LOCALLY",
     "sender": "sender@example.org",
     "recipient": "OWNER_CONFIRMED@example.org",
     "recipient_confirmed": true
   }
   ```

   Replace all placeholders locally. Never place credentials in chat, shell
   arguments, or the repository. The recipient flag is the owner's explicit
   confirmation, not a default. TLS is implicit from connection start with
   certificate validation; there is no plaintext or STARTTLS fallback.
2. With assignments already in the private state and all assigned sessions
   stopped, establish a baseline:

   ```sh
   python3 -B scripts/watchdog.py --state "$STATE" quota-reset
   ```

   This baselines only current recognized errors and sends nothing. It rejects
   active assigned sessions; if a read fails, the baseline is not changed. A
   non-error message is never baselined, even if it subsequently gains an error
   with the same ID. Run this again after adding an assignment if
   historical failures in that session must not be treated as new; doing so
   explicitly starts a new incident for all assigned sessions.
3. Arrange the existing one-shot deterministic automation to invoke the
   following after the monitored GPT execution stops, or run it manually:

   ```sh
   python3 -B scripts/watchdog.py --state "$STATE" quota-check --email-config /absolute/private/mail.json
   ```

   `reset_required` means no baseline was established. `unconfigured` means no
   send and no dedup marker. `unavailable` means the read or configuration failed,
   not that usage is healthy. `running` means the shared OpenCode service still
   reports the affected session active, so no send was attempted; schedule
   another one-shot check after it stops. The activity read is a snapshot, not
   a process lease, and cannot establish the status of detached processes.
   A recognized newer error on a session not reported active emits a fixed
   email. The private alert ledger deduplicates globally across
   assigned sessions: an uncertain send is recorded before network I/O and is
   never automatically retried. SMTP acceptance is not proof of inbox delivery
   or reading. SMTP errors and response details are never logged.
4. After inspecting the incident and deciding a new incident is appropriate,
   explicitly run `quota-reset` again. It increments the incident epoch and
   baselines current messages, without deleting the ledger. There is no automatic
   reset or inferred window. Resetting can permit a duplicate after an uncertain
   earlier delivery; make that decision deliberately.

No automation is installed by this change; if no independent one-shot runner is
arranged, notifications are not automatic and may never be sent after a GPT
failure. Owner configuration and a confirmed recipient are still required. Offline
tests use fake SMTP; no actual email or end-to-end delivery is claimed. Automatic
post-stop triggering remains [follow-up #205](https://github.com/thyvini/lexscholar/issues/205);
the one-shot command and activity check do not themselves subscribe to completion.

## Verification ($16e)

- RED: `python3 -B -m unittest discover -s tests/tooling -v`: 5 tests,
  4 assertion failures against initial no-op classifier/notifier.
- GREEN: same command: 16 tests passed (classification, native projection,
  bounded reads, independent work, atomic persistence, stale revision,
  duplicate writers, dependency cycles, private HTTPS, redirects and
  uncertain/success dedup). Entirely offline, fake transport; no ntfy sent.
- `scripts/check.sh`: Release solution build with `-warnaserror` passed.
- Review regressions: two assertion failures before the fixes, then 18 offline
  tests passed; classification uses the time after each assignment's observation,
  and partial reads preserve known permission, question and failure signals.
- Synthetic recovery follow-up: a FIFO-held writer's metadata had no busy,
  idle or outcome fields but the previous watchdog recorded `busy: false`.
  Regression tests now require unknown status and preserve deadline alerts.
  On installed v2.4.2, `/api/session/active` returned `running` for the
  developer's current session; the held writer's native active state was not
  captured, and that endpoint does not establish detached-process state.
- Native smoke: only this developer's session metadata, forms and permissions
  queried; verified `data` envelope and zero pending forms/permissions. No
  messages, credentials or unrelated session contents inspected.
- CI runs the full .NET suite on the PR; parent owns tooling CI wiring.
  No installed scheduler or end-to-end private ntfy delivery is claimed.
