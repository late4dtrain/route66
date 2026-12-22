"""Exchange an ephemeral age recipient and ciphertext between two runners of one workflow run."""

import hashlib
import json
import os
import re
import subprocess
import sys
import time
from pathlib import Path

from azure_scope import DEPLOYMENT, NUMBER, REPOSITORY, SHA, capture, github, require, setting, utc

from live_identity import validate_manifest

LIMIT = 65536


def binding():
    require(os.environ["GITHUB_REPOSITORY"] == REPOSITORY, "Unexpected repository")
    return {key: setting(key, pattern) for key, pattern in (
        ("GITHUB_RUN_ID", NUMBER), ("GITHUB_RUN_ATTEMPT", NUMBER), ("GITHUB_REPOSITORY_ID", NUMBER),
        ("GITHUB_SHA", SHA), ("CANDIDATE_SHA", SHA), ("HEAD_SHA", SHA), ("BASE_SHA", SHA),
        ("PR_NUMBER", "0|" + NUMBER))}


def folder():
    return Path(os.environ["RUNNER_TEMP"])


def original_attempt():
    _, run, attempt = setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT).split("-")
    require(run == setting("GITHUB_RUN_ID", NUMBER) and int(attempt) <= int(setting("GITHUB_RUN_ATTEMPT", NUMBER)),
            "Unexpected original deployment")
    return attempt


def name(kind, attempt=None):
    require(kind in ("recipient", "envelope"), "Invalid artifact kind")
    return "route66-{}-{}-{}".format(setting("GITHUB_RUN_ID", NUMBER), attempt or setting("GITHUB_RUN_ATTEMPT", NUMBER), kind)


def artifact(kind, attempt=None):
    run = setting("GITHUB_RUN_ID", NUMBER)
    expected = name(kind, attempt)
    result = github(f"actions/runs/{run}/artifacts?name={expected}&per_page=2")
    entries = result["artifacts"]
    require(result["total_count"] == len(entries) <= 1, "Ambiguous artifact")
    if not entries:
        return None
    item = entries[0]
    require(item["name"] == expected and not item["expired"] and 0 < item["size_in_bytes"] <= (16384 if kind == "recipient" else LIMIT)
            and re.fullmatch(NUMBER, str(item["id"])) and re.fullmatch("sha256:[a-f0-9]{64}", item["digest"]),
            "Invalid artifact metadata")
    if item.get("workflow_run"):
        require(str(item["workflow_run"]["id"]) == run, "Cross-run artifact")
    return item


def wait_for(kind):
    deadline = time.monotonic() + (420 if kind == "recipient" else 1500)
    while time.monotonic() < deadline:
        item = artifact(kind)
        if item:
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                print(f"id={item['id']}\ndigest={item['digest']}", file=output)
            return
        time.sleep(12)
    raise TimeoutError("Missing handoff")


def purge():
    # Re-running a failed deletion increments GITHUB_RUN_ATTEMPT, but does not recreate the artifacts.
    attempt = original_attempt()
    for kind in ("recipient", "envelope"):
        item = artifact(kind, attempt)
        if item:
            capture("gh", "api", "--method", "DELETE", f"repos/{REPOSITORY}/actions/artifacts/{item['id']}")
            require(artifact(kind, attempt) is None, "Artifact purge is unconfirmed")


def read(kind):
    # Both pinned artifact actions use single-file, unarchived mode.
    path, = (folder() / "incoming").iterdir()
    require(path.name == name(kind) and path.is_file() and not path.is_symlink() and
            0 < path.stat().st_size <= LIMIT, "Unexpected input")
    data = path.read_bytes()
    require("sha256:" + hashlib.sha256(data).hexdigest() == os.environ["ARTIFACT_DIGEST"], "Artifact changed")
    return data


def prepare():
    require(original_attempt() == os.environ["GITHUB_RUN_ATTEMPT"], "Restart the full workflow to retest")
    key = folder() / "identity"
    capture("age-keygen", "-o", str(key))
    recipient = capture("age-keygen", "-y", str(key)).decode().strip()
    (folder() / name("recipient")).write_text(json.dumps(dict(context=binding(), key=recipient)))


def public_key():
    data = json.loads(read("recipient"))
    require(set(data) == {"context", "key"} and data["context"] == binding()
            and re.fullmatch(r"age1pq1[023456789acdefghjklmnpqrstuvwxyz]{1952}", data["key"]),
            "Invalid recipient or context")
    return data["key"]


def deployment():
    context = binding()
    return f"ci-{context['GITHUB_RUN_ID']}-{context['GITHUB_RUN_ATTEMPT']}"


def encrypt(record, manifest):
    require(record["candidate"] == os.environ["CANDIDATE_SHA"] and record["deployment"] == deployment(),
            "Unexpected release target")
    validate_manifest(manifest, deployment())
    recipient = public_key()
    packet = dict(context=binding(), expires=min(utc() + 600, record["expires"]),
                  recipient=hashlib.sha256(recipient.encode()).hexdigest(), manifest=manifest)
    require(packet["expires"] > utc(), "Deployment expired")
    ciphertext = capture("age", "-r", recipient, input=json.dumps(packet).encode())
    require(len(ciphertext) <= LIMIT, "Oversize envelope")
    (folder() / name("envelope")).write_bytes(ciphertext)


def validate_recipient():
    capture("age", "-r", public_key(), input=b"")


def decrypt():
    key = folder() / "identity"
    try:
        recipient = capture("age-keygen", "-y", str(key)).strip()
        packet = json.loads(capture("age", "-d", "-i", str(key), input=read("envelope")))
    finally:
        key.unlink(missing_ok=True)
    require(set(packet) == {"context", "expires", "recipient", "manifest"}
            and packet["context"] == binding() and utc() < packet["expires"] <= utc() + 600
            and packet["recipient"] == hashlib.sha256(recipient).hexdigest(), "Invalid envelope")
    validate_manifest(packet["manifest"], deployment())
    return packet["manifest"]


def execute():
    from run_live_tests import run
    result = run(Path("candidate").resolve(), decrypt(), os.environ["SQL_ACCEPTED"] == "true")
    with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as output:
        print(os.environ["CANDIDATE_SHA"], result, file=output)


def current():
    context = binding()
    if context["PR_NUMBER"] == "0":
        return True
    pr = github("pulls/" + context["PR_NUMBER"])
    return (pr["state"] == "open" and not pr["draft"] and pr["head"]["sha"] == context["HEAD_SHA"]
            and pr["base"]["sha"] == context["BASE_SHA"] and pr["merge_commit_sha"] == context["CANDIDATE_SHA"])


def monitor():
    require(current(), "Candidate no longer current")
    # Never pass the polling token to the launcher. Candidate code runs only inside the disposable container.
    env = {k: v for k, v in os.environ.items() if k in
           set(binding()) | {"PATH", "HOME", "RUNNER_TEMP", "GITHUB_STEP_SUMMARY", "GITHUB_REPOSITORY",
                             "SQL_ACCEPTED", "ARTIFACT_DIGEST"}}
    with subprocess.Popen([sys.executable, "-B", __file__, "execute"], env=env) as process:
        try:
            while process.poll() is None:
                try:
                    process.wait(45)
                except subprocess.TimeoutExpired:
                    require(current(), "PR closed or superseded")
            require(process.returncode == 0, "Full live suite failed")
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(60)
                except subprocess.TimeoutExpired:
                    process.kill()


if __name__ == "__main__":
    try:
        operation = sys.argv[1]
        if operation == "wait":
            wait_for(sys.argv[2])
        else:
            {"prepare": prepare, "recipient": validate_recipient, "monitor": monitor, "execute": execute,
             "purge": purge}[operation]()
    except Exception:
        sys.exit("::error::Live tests or confidential handoff failed. No private diagnostics were uploaded.")
