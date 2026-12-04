"""One-shot Conductor watchdog; never starts, resumes or replaces a writer."""
import argparse
import contextlib
import fcntl
import json
import math
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import notify
import quota_mail

FIELDS = set("card task role session worktree branch pr dependencies decisions state progress checkpoint blockers attempts wait alert_epoch".split())


ISO_RESET_RE = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:Z|[+-]\d{2}:\d{2})$")


def parse_gemini_usage(payload):
    if not isinstance(payload, dict) or payload.get("status") != "SUCCESS":
        raise ValueError("agy usage did not succeed")
    command = payload.get("command")
    if not isinstance(command, dict) or command.get("name") != "usage":
        raise ValueError("unexpected agy command payload")
    data = command.get("data")
    groups = data.get("groups") if isinstance(data, dict) else None
    if not isinstance(groups, list):
        raise ValueError("missing quota groups")
    gemini = next((g for g in groups if isinstance(g, dict) and g.get("name") == "Gemini Models"), None)
    if not isinstance(gemini, dict) or not isinstance(gemini.get("buckets"), list) or not gemini["buckets"]:
        raise ValueError("missing Gemini Models quota buckets")
    buckets = []
    for bucket in gemini["buckets"]:
        if not isinstance(bucket, dict):
            raise ValueError("invalid quota bucket")
        bucket_id = bucket.get("id")
        name = bucket.get("name")
        window = bucket.get("window")
        fraction = bucket.get("remaining_fraction")
        reset_time = bucket.get("reset_time")
        if not all(isinstance(v, str) and v.strip() for v in (bucket_id, name, window, reset_time)):
            raise ValueError("missing quota bucket metadata")
        if not ISO_RESET_RE.fullmatch(reset_time):
            raise ValueError("invalid quota reset timestamp")
        if type(fraction) not in (int, float) or not math.isfinite(fraction) or not 0.0 <= fraction <= 1.0:
            raise ValueError("invalid remaining fraction")
        buckets.append({
            "id": bucket_id,
            "name": name,
            "window": window,
            "remaining_fraction": float(fraction),
            "reset_time": reset_time,
        })
    return buckets


def gemini_usage():
    result = subprocess.run(["agy", "usage", "--json"], capture_output=True, text=True, timeout=30, check=True)
    return parse_gemini_usage(json.loads(result.stdout))


def quota_check(state, persist, config, threshold=5.0, usage=gemini_usage, transport=None):
    if type(threshold) not in (int, float) or not math.isfinite(threshold) or not 0.0 <= threshold <= 100.0:
        raise ValueError("threshold must be between 0 and 100")
    try:
        buckets = usage()
    except (ValueError, OSError, KeyError, TypeError, subprocess.SubprocessError):
        return {"status": "unavailable"}
    epoch = state.get("quota", {"epoch": 0}).get("epoch", 0)
    results = {}
    for bucket in buckets:
        remaining_pct = round(bucket["remaining_fraction"] * 100.0, 1)
        if bucket["remaining_fraction"] * 100.0 > threshold:
            status = "ok"
        else:
            incident = f'gemini-quota:{epoch}:{bucket["id"]}:{bucket["reset_time"]}'
            text = quota_mail.format_alert(bucket["name"], remaining_pct, bucket["reset_time"], float(threshold))
            try:
                status = quota_mail.deliver(config, incident, state["alerts"], persist, text, transport)
            except (ValueError, OSError, KeyError, TypeError):
                status = "configuration_error"
        results[bucket["id"]] = {
            "status": status,
            "remaining_percent": remaining_pct,
            "reset_time": bucket["reset_time"],
        }
    return results


def quota_reset(state, persist):
    current = state.get("quota", {"epoch": 0})
    state["quota"] = {"epoch": current.get("epoch", 0) + 1}
    persist()


def classify(task, native, now):
    if task["state"] == "done":
        return "done"
    for flag, kind in (("permission", "permission"), ("form", "question"), ("failed", "failure"), ("unavailable", "observation_unavailable")):
        if native.get(flag):
            return kind
    if task["blockers"] or task["state"] == "blocked":
        return "blocked"
    if task["wait"]:
        return "expected_wait" if now < task["wait"]["until"] else "wait_expired"
    if now >= task["checkpoint"]:
        return "checkpoint_expired"
    return "status_unknown" if native.get("status_unknown") else "healthy"


def validate(state):
    tasks = state["tasks"]
    owners = {"session": set(), "worktree": set(), "branch": set()}
    for key, t in tasks.items():
        if set(t) != FIELDS or key != t["card"] or not re.fullmatch(r"\$[a-z0-9]+", key):
            raise ValueError("invalid assignment fields/card")
        for name in ("task", "role", "progress", "branch"):
            if not isinstance(t[name], str) or not t[name].strip():
                raise ValueError("missing assignment text")
        if not re.fullmatch(r"ses_[A-Za-z0-9]+", t["session"]):
            raise ValueError("invalid session")
        if not Path(t["worktree"]).is_absolute() or str(Path(t["worktree"]).resolve()) != t["worktree"]:
            raise ValueError("worktree must be canonical absolute path")
        if t["state"] not in {"working", "blocked", "done"} or type(t["checkpoint"]) not in (int, float) or not math.isfinite(t["checkpoint"]):
            raise ValueError("invalid state/checkpoint")
        for name in ("attempts", "alert_epoch"):
            if type(t[name]) is not int or t[name] < 0:
                raise ValueError("invalid counter")
        for name in ("dependencies", "decisions", "blockers"):
            if not isinstance(t[name], list) or any(not isinstance(x, str) for x in t[name]):
                raise ValueError("invalid list")
        if t["pr"] is not None and (type(t["pr"]) is not int or t["pr"] < 1):
            raise ValueError("PR must be a positive number or null")
        wait = t["wait"]
        if wait is not None and (set(wait) != {"kind", "until"} or wait["kind"] not in {"ci", "command", "external"} or type(wait["until"]) not in (int, float) or not math.isfinite(wait["until"])):
            raise ValueError("invalid bounded wait")
        if t["state"] != "done":
            for field, used in owners.items():
                if t[field] in used:
                    raise ValueError("duplicate writer assignment")
                used.add(t[field])
        if any(d not in tasks or d == key for d in t["dependencies"]):
            raise ValueError("unknown/self dependency")
    def visit(key, seen):
        if key in seen:
            raise ValueError("cyclic dependencies")
        for dependency in tasks[key]["dependencies"]:
            visit(dependency, seen | {key})
    for key in tasks:
        visit(key, set())


def atomic_write(path, value):
    fd, temporary = tempfile.mkstemp(prefix=".watchdog-", dir=path.parent)
    try:
        with os.fdopen(fd, "w") as output:
            json.dump(value, output, indent=2, allow_nan=False)
            output.write("\n")
            output.flush()
            os.fsync(output.fileno())
        os.replace(temporary, path)
        directory = os.open(path.parent, os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


@contextlib.contextmanager
def locked(path):
    path = Path(path).absolute()
    if not path.parent.is_dir() or path.parent.stat().st_mode & 0o077:
        raise ValueError("create private state directory (0700) first")
    fd = os.open(str(path) + ".lock", os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "w") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        if path.is_symlink():
            raise ValueError("state cannot be a symlink")
        state = json.loads(path.read_text()) if path.exists() else {"version": 1, "revision": 0, "tasks": {}, "alerts": {}, "observations": {}}
        if state["version"] != 1:
            raise ValueError("unknown state version")
        validate(state)
        yield state, lambda: atomic_write(path, state)


def api(path):
    result = subprocess.run(["opencode", "api", "get", path], capture_output=True, text=True, timeout=10, check=True)
    return json.loads(result.stdout)["data"]


def observe(session, request=api):
    """Retry each targeted read once, preserving independently observed signals."""
    result = {}
    root = "/api/session/" + session
    for suffix in ("", "/permission", "/form"):
        for attempt in range(2):
            try:
                value = request(root + suffix)
                if suffix == "":
                    outcome = value.get("outcome")
                    result["failed"] = None if outcome is None else outcome == "failed"
                    # Session timestamps do not prove current execution state.
                    result["busy"] = None
                    result["status_unknown"] = True
                elif suffix == "/permission":
                    result["permission"] = bool(value)
                else:
                    result["form"] = bool(value)
                break
            except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError):
                if attempt == 1:
                    result["unavailable"] = True
    return result


def check(state, persist, config=None, observer=observe, now=None):
    results = {}
    for card, task in state["tasks"].items():
        if task["state"] == "done":
            results[card] = {"kind": "done"}
            continue
        native = observer(task["session"])
        observed_at = time.time() if now is None else now
        kind = classify(task, native, observed_at)
        if kind == "healthy" and any(state["tasks"][d]["state"] != "done" for d in task["dependencies"]):
            kind = "dependency_wait"
        state["observations"][card] = {"kind": kind, "at": observed_at, **native}
        results[card] = {"kind": kind}
        persist()
        if kind in notify.KINDS:
            incident_kind = "observation_unavailable_v2" if kind == "observation_unavailable" else kind
            incident = {"id": f'{card}:{task["session"]}:{task["alert_epoch"]}:{incident_kind}',
                        "kind": kind, "card": card, "pr": task["pr"]}
            try:
                results[card]["notification"] = notify.deliver(config, incident, state["alerts"], persist)
            except (ValueError, OSError, KeyError, TypeError):
                results[card]["notification"] = "configuration_error"
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--state", required=True)
    sub = parser.add_subparsers(dest="command", required=True)
    put = sub.add_parser("put", help="atomic full assignment; optimistic revision required")
    put.add_argument("--revision", required=True, type=int)
    put.add_argument("--assignment", required=True, help="private JSON file")
    sub.add_parser("show")
    run = sub.add_parser("check")
    run.add_argument("--notify-config")
    quota = sub.add_parser("quota-check", help="check Gemini plan quota via `agy usage --json` and alert below threshold")
    quota.add_argument("--email-config")
    quota.add_argument("--threshold", type=float, default=5.0, help="remaining percentage threshold (0-100, default: 5.0)")
    sub.add_parser("quota-reset", help="explicitly increment the Gemini quota alert epoch without deleting the alert ledger")
    args = parser.parse_args()
    with locked(args.state) as (state, persist):
        if args.command == "put":
            if state["revision"] != args.revision:
                raise ValueError("stale revision; reread state")
            assignment = json.loads(Path(args.assignment).read_text())
            old = state["tasks"].get(assignment["card"])
            if old and old["state"] != "done" and any(old[k] != assignment[k] for k in ("session", "worktree", "branch")):
                raise ValueError("writer handoff requires old assignment marked done after fencing")
            state["tasks"][assignment["card"]] = assignment
            validate(state)
            state["revision"] += 1
            persist()
            print(json.dumps({"revision": state["revision"]}))
        elif args.command == "check":
            print(json.dumps(check(state, persist, args.notify_config), sort_keys=True))
        elif args.command == "quota-check":
            print(json.dumps(quota_check(state, persist, args.email_config, threshold=args.threshold), sort_keys=True))
        elif args.command == "quota-reset":
            quota_reset(state, persist)
            print(json.dumps({"quota": "reset"}))
        else:
            print(json.dumps(state, indent=2))


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, TypeError, subprocess.SubprocessError):
        raise SystemExit("Watchdog stopped: invalid/inaccessible state or configuration; inspect locally.")
