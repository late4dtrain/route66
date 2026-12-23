"""Exchange the test runner's public key and return grants between two ephemeral GitHub runners."""

import hashlib
import json
import os
import re
import subprocess
import sys
import time
from datetime import datetime
from pathlib import Path

import azure_scope
from azure_scope import (DEPLOYMENT, NUMBER, REPOSITORY, SHA, capture, github, require,
                         require_route66_job, setting, utc)
from live_identity import validate_manifest

LIMITS = {"setup": 8192, "recipient": 16384, "envelope": 65536}
WAIT = {"setup": 420, "recipient": 420, "envelope": 1500}
FRESH = 420
SKEW = 15


class Deferred(ValueError):
    """The setup runner rejected admission without issuing a grant."""


class ProvisioningFailed(RuntimeError):
    """No test envelope can arrive from the failed setup job."""


def binding():
    require_route66_job()
    context = {key: setting(key, pattern) for key, pattern in (
        ("GITHUB_RUN_ID", NUMBER), ("GITHUB_RUN_ATTEMPT", NUMBER), ("GITHUB_REPOSITORY_ID", NUMBER),
        ("GITHUB_REPOSITORY_OWNER_ID", NUMBER), ("GITHUB_WORKFLOW_SHA", SHA),
        ("GITHUB_SHA", SHA), ("CANDIDATE_SHA", SHA))}
    ref, event = os.environ["GITHUB_REF"], os.environ["GITHUB_EVENT_NAME"]
    workflow = os.environ["GITHUB_WORKFLOW_REF"]
    if event == "workflow_dispatch" and ref == "refs/heads/main":
        callers = ("azure-preflight", "integration-tests")
        require(context["GITHUB_SHA"] == context["CANDIDATE_SHA"], "Unexpected main candidate")
    else:
        require(event == "push" and ref == "refs/tags/" + azure_scope.release_label()
                and ref.startswith("refs/tags/v"), "Unexpected handoff ref")
        callers = ("release",)
    require(os.environ["RUNNER_ENVIRONMENT"] == "github-hosted"
            and context["GITHUB_WORKFLOW_SHA"] in (context["GITHUB_SHA"], context["CANDIDATE_SHA"])
            and workflow in {f"{REPOSITORY}/.github/workflows/{caller}.yml@{ref}" for caller in callers},
            "Unexpected runner or caller")
    return dict(context, GITHUB_WORKFLOW_REF=workflow, GITHUB_EVENT_NAME=event, GITHUB_REF=ref)


def folder():
    return Path(os.environ["RUNNER_TEMP"])


def deployment():
    return "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", NUMBER)


def original_attempt():
    _, run, attempt = setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT).split("-")
    require(run == setting("GITHUB_RUN_ID", NUMBER) and int(attempt) <= int(setting("GITHUB_RUN_ATTEMPT", NUMBER)),
            "Unexpected original deployment")
    return attempt


def name(kind, attempt=None):
    require(kind in LIMITS, "Invalid artifact kind")
    return "route66-{}-{}-{}".format(setting("GITHUB_RUN_ID", NUMBER), attempt or setting("GITHUB_RUN_ATTEMPT", NUMBER), kind)


def epoch(value):
    when = datetime.fromisoformat(value)
    require(when.tzinfo is not None, "Missing artifact time zone")
    return int(when.timestamp())


class PendingMetadata(ValueError):
    """GitHub has not yet returned a complete run-scoped artifact listing."""


def artifact(kind, attempt=None):
    run = setting("GITHUB_RUN_ID", NUMBER)
    expected = name(kind, attempt)
    result = github(f"actions/runs/{run}/artifacts?name={expected}&per_page=2")
    entries = result["artifacts"]
    count = result["total_count"]
    require(type(count) is int and 0 <= count <= 1 and isinstance(entries, list) and len(entries) <= 1,
            "Ambiguous artifact")
    if count != len(entries):
        raise PendingMetadata("Listing changed during publication")
    if not entries:
        return None
    item = entries[0]
    require(item["name"] == expected and item["expired"] is False
            and re.fullmatch(NUMBER, str(item["id"])), "Invalid artifact identity")
    if item.get("workflow_run") is not None:
        require(str(item["workflow_run"]["id"]) == run, "Cross-run artifact")
    if item.get("digest") in (None, "") or item.get("size_in_bytes") in (None, 0):
        raise PendingMetadata("Incomplete artifact metadata")
    require(type(item["size_in_bytes"]) is int and 0 < item["size_in_bytes"] <= LIMITS[kind]
            and re.fullmatch("sha256:[a-f0-9]{64}", item["digest"]), "Invalid artifact metadata")
    # Purge also handles old attempts. Only a receiver needs fresh evidence.
    if attempt is None:
        now = utc()
        require(now - FRESH <= epoch(item["created_at"]) <= now + SKEW and now < epoch(item["expires_at"]),
                "Stale artifact")
    return item


def lookup(kind, attempt=None):
    # Retry reads only. Every response still has to pass the full identity and digest checks.
    for delay in (0, 1, 2, 4, 8):
        if delay:
            time.sleep(delay)
        try:
            return artifact(kind, attempt)
        except (PendingMetadata, OSError, subprocess.SubprocessError, json.JSONDecodeError):
            if delay == 8:
                print(f"::error::Unable to confirm {kind} artifact metadata after five reads.", flush=True)
                raise
            print(f"Retrying incomplete {kind} artifact lookup.", flush=True)


def provisioning_failed():
    """Use the current attempt only. Job status can stop a wait, never authorise a handoff."""
    run = setting("GITHUB_RUN_ID", NUMBER)
    attempt = setting("GITHUB_RUN_ATTEMPT", NUMBER)
    try:
        jobs = github(f"actions/runs/{run}/attempts/{attempt}/jobs?per_page=100")["jobs"]
        return any(job.get("name") in ("provision / main", "test / provision / release")
                   and job.get("run_id") == int(run) and job.get("run_attempt") == int(attempt)
                   and job.get("status") == "completed"
                   and job.get("conclusion") in ("failure", "cancelled", "timed_out")
                   for job in jobs)
    except (OSError, subprocess.SubprocessError, KeyError, TypeError, AttributeError, ValueError):
        # The normal artifact deadline still applies if the optional status read fails.
        return False


def wait_for(kind):
    deadline = time.monotonic() + WAIT[kind]
    check_status = kind == "envelope" and "azure-preflight.yml@" not in os.environ.get("GITHUB_WORKFLOW_REF", "")
    next_check = 0
    while time.monotonic() < deadline:
        item = lookup(kind)
        if item:
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                print(f"id={item['id']}\ndigest={item['digest']}", file=output)
            return
        if check_status and time.monotonic() >= next_check:
            if provisioning_failed():
                raise ProvisioningFailed()
            next_check = time.monotonic() + 36
        time.sleep(12)
    raise TimeoutError("Missing handoff")


def remove_artifact(kind, attempt):
    # The run-scoped listing can lag behind DELETE. Never delete a replacement ID.
    item = lookup(kind, attempt)
    if item is None:
        return
    try:
        capture("gh", "api", "--method", "DELETE", f"repos/{REPOSITORY}/actions/artifacts/{item['id']}")
    except (OSError, subprocess.SubprocessError):
        # The server may have committed even though its reply was lost.
        print(f"::warning::Checking uncertain {kind} deletion for attempt {attempt}.", flush=True)
    for delay in (0, 1, 2, 4, 8):
        if delay:
            time.sleep(delay)
        try:
            current = artifact(kind, attempt)
        except (PendingMetadata, OSError, subprocess.SubprocessError, json.JSONDecodeError):
            continue
        if current is None:
            print(f"Confirmed {kind} absent for attempt {attempt}.", flush=True)
            return
        require(current["id"] == item["id"], "Artifact changed during purge")
    raise ValueError("Artifact purge is unconfirmed")


def purge(*, all_attempts=False):
    # A retry of cleanup can still refer to the original attempt. A complete
    # release retry must also reconcile artifacts left by interrupted attempts.
    require_route66_job()
    original = int(original_attempt())
    attempts = range(1, int(os.environ["GITHUB_RUN_ATTEMPT"]) + 1) if all_attempts else (original,)
    failed = False
    for attempt in attempts:
        for kind in LIMITS:
            try:
                remove_artifact(kind, str(attempt))
            except Exception:
                print(f"::error::Could not verify {kind} removal for attempt {attempt}.", flush=True)
                # Try the remaining artifacts, but never report a partial purge as success.
                failed = True
    require(not failed, "Handoff purge could not be verified")


def digest(data):
    return hashlib.sha256(data).hexdigest()


def read(kind):
    path, = (folder() / "incoming" / kind).iterdir()
    require(path.name == name(kind) and path.is_file() and not path.is_symlink()
            and 0 < path.stat().st_size <= LIMITS[kind], "Unexpected input")
    data = path.read_bytes()
    require("sha256:" + digest(data) == os.environ["ARTIFACT_DIGEST"], "Artifact changed")
    return data


def public_key(value):
    require(isinstance(value, str) and re.fullmatch(r"age1pq1[023456789acdefghjklmnpqrstuvwxyz]{1952}", value),
            "Invalid recipient")
    return value


def identity():
    return folder() / "identity"


def dispose():
    identity().unlink(missing_ok=True)


def new_key():
    require(original_attempt() == os.environ["GITHUB_RUN_ATTEMPT"], "Restart the full workflow to retest")
    capture("age-keygen", "-o", str(identity()))
    return public_key(capture("age-keygen", "-y", str(identity())).decode().strip())


def send(kind, packet, *recipients):
    data = json.dumps(dict(packet, kind=kind, context=binding())).encode()
    require(len(recipients) == {"setup": 0, "recipient": 2, "envelope": 1}[kind],
            "Unexpected recipient count")
    if recipients:
        args = [arg for key in recipients for arg in ("-r", public_key(key))]
        data = capture("age", *args, input=data)
    require(0 < len(data) <= LIMITS[kind], "Unexpected handoff size")
    with (folder() / name(kind)).open("xb") as output:
        output.write(data)


def receive(kind, fields, lifetime, data=None):
    if data is None:
        data = read(kind)
    if kind != "setup":
        data = capture("age", "-d", "-i", str(identity()), input=data)
    packet = json.loads(data)
    now = utc()
    require(set(packet) == {"kind", "context", "issued", "expires"} | fields
            and packet["kind"] == kind and packet["context"] == binding()
            and type(packet["issued"]) is int and type(packet["expires"]) is int
            and packet["issued"] <= now + SKEW and packet["issued"] < packet["expires"]
            and now < packet["expires"] <= packet["issued"] + lifetime, "Invalid or stale handoff")
    return packet


def setup():
    key = new_key()
    now = utc()
    send("setup", dict(issued=now, expires=now + FRESH, key=key))


def prepare():
    offer = receive("setup", {"key"}, FRESH)
    key = new_key()
    now = utc()
    send("recipient", dict(issued=now, expires=now + WAIT["envelope"], key=key,
                           setup=digest(read("setup"))), offer["key"], key)


def request(*, initial):
    # Require a fresh request at admission. The same request stays valid during provisioning.
    packet = receive("recipient", {"setup", "key"}, WAIT["envelope"])
    require(packet["setup"] == digest((folder() / name("setup")).read_bytes())
            and (not initial or utc() - packet["issued"] <= FRESH), "Unbound or stale request")
    public_key(packet["key"])
    return packet


def validate_recipient():
    capture("age", "-r", request(initial=True)["key"], input=b"")


def reply(packet, manifest, deadline):
    now = utc()
    expires = min(now + 600, deadline, packet["expires"])
    require(expires > now, "Deployment expired")
    send("envelope", dict(issued=now, expires=expires, request=digest(read("recipient")),
                          manifest=manifest), packet["key"])


def defer():
    try:
        reply(request(initial=True), {"deferred": deployment()}, utc() + 600)
    finally:
        dispose()


def encrypt(record, manifest):
    try:
        require(record["candidate"] == os.environ["CANDIDATE_SHA"] and record["deployment"] == deployment()
                and record["release"] == azure_scope.release_label(), "Unexpected release target")
        validate_manifest(manifest, deployment(), release=record["release"])
        packet = request(initial=False)
        reply(packet, manifest, record["expires"])
    finally:
        dispose()


def decrypt():
    try:
        packet = receive("envelope", {"request", "manifest"}, 600)
        original = (folder() / name("recipient")).read_bytes()
        require(packet["request"] == digest(original), "Wrong handoff request")
        observation = receive("recipient", {"setup", "key"}, WAIT["envelope"], original)
        require(packet["expires"] <= observation["expires"],
                "Validity changed")
    finally:
        dispose()
    if packet["manifest"] == {"deferred": deployment()}:
        raise Deferred("Prior grants still active")
    validate_manifest(packet["manifest"], deployment(), release=azure_scope.release_label())
    return packet["manifest"]


def execute():
    from run_live_tests import run
    manifest = decrypt()
    result = run(Path("candidate").resolve(), manifest, os.environ["SQL_ACCEPTED"] == "true")
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as output:
        print(os.environ["CANDIDATE_SHA"], result, file=output)


if __name__ == "__main__":
    try:
        operation = sys.argv[1]
        if operation == "wait":
            wait_for(sys.argv[2])
        elif operation == "purge-all":
            purge(all_attempts=True)
        else:
            {"setup": setup, "prepare": prepare, "recipient": validate_recipient, "execute": execute,
             "dispose": dispose, "purge": purge}[operation]()
    except Deferred:
        sys.exit("::error::Deployment deferred. Check the setup job for the safe retry time.")
    except ProvisioningFailed:
        sys.exit("::error::Provisioning failed before handoff. Check the provisioning and cleanup jobs.")
    except Exception:
        if len(sys.argv) == 3 and sys.argv[1] == "wait" and sys.argv[2] in LIMITS:
            sys.exit(f"::error::Could not verify the run-bound {sys.argv[2]} artifact before download.")
        if sys.argv[1:] in (["purge"], ["purge-all"]):
            sys.exit("::error::Handoff artifact cleanup unverified. Check this run's artifact inventory.")
        sys.exit("::error::Live tests or confidential handoff failed. No private diagnostics were uploaded.")
