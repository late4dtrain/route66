"""Exercise a fresh, provider-free AzureRM backend on main or a protected proof tag.

The caller must first verify the OIDC principal, reviewed storage scope and
absence of both the run-specific state key and its workspace prefix. Never
retry a used run ID. Leave the empty remote state for operator reconciliation.
"""

import json
import os
import re
import shutil
import signal
import subprocess
import time
from pathlib import Path
from tempfile import TemporaryDirectory

from azure_deployment import terraform_command
from azure_scope import GUID, NUMBER, require, require_route66_job, setting, utc


ROOT = Path(__file__).resolve().parents[2] / "deploy/azure/terraform"
VERSION = "1.16.6"


def require_state_context():
    require_route66_job()
    ref = os.environ["GITHUB_REF"]
    client = os.environ.get("PROVISIONER", "AZURE_CLIENT_ID")
    main = ref == "refs/heads/main" and client == "AZURE_CLIENT_ID"
    proof = (client == "AZURE_RELEASE_CLIENT_ID" and re.fullmatch(r"refs/tags/v-oidc-proof-[1-9][0-9]*", ref)
             and re.fullmatch("[a-f0-9]{64}", os.environ.get("DRILL_SHA256", "")))
    require((main or proof) and os.environ["GITHUB_REF_PROTECTED"] == "true"
            and os.environ["GITHUB_EVENT_NAME"] == "workflow_dispatch"
            and os.environ["RUNNER_ENVIRONMENT"] == "github-hosted", "Unexpected state drill context")


def _environment(subscription, run):
    require_state_context()
    require(run == f"ci-{setting('GITHUB_RUN_ID', NUMBER)}-{setting('GITHUB_RUN_ATTEMPT', '1')}"
            and subscription == setting("ARM_SUBSCRIPTION_ID", GUID).lower(), "Unexpected state drill target")
    # Never inherit credential fallbacks, debug logging, a different workspace or injected CLI arguments.
    env = {name: os.environ[name] for name in (
        "PATH", "ACTIONS_ID_TOKEN_REQUEST_URL", "ACTIONS_ID_TOKEN_REQUEST_TOKEN",
        "ARM_CLIENT_ID", "ARM_TENANT_ID", "ARM_SUBSCRIPTION_ID",
        "TERRAFORM_STATE_RESOURCE_GROUP_NAME", "TERRAFORM_STATE_STORAGE_ACCOUNT_NAME", "TERRAFORM_STATE_CONTAINER_NAME")}
    require(all(env.values()), "Missing workflow or backend setting")
    modes = dict(ARM_USE_CLI="false", ARM_USE_OIDC="true", ARM_USE_AZUREAD="true")
    require(all(os.environ.get(k, v) == v for k, v in modes.items()), "Unexpected backend authentication mode")
    return dict(env, **modes, DEPLOYMENT_ID=run, TF_IN_AUTOMATION="true", CHECKPOINT_DISABLE="1",
                TERRAFORM_DEADLINE=str(utc() + 300))


def _communicate(process, *, timeout, answer=None):
    try:
        return process.communicate(answer, timeout=timeout)
    except subprocess.TimeoutExpired:
        # Either process could own a lease. Allow Terraform to release it,
        # and drain diagnostic pipes without printing their contents.
        process.send_signal(signal.SIGINT)
        try:
            process.communicate(timeout=30)
        except subprocess.TimeoutExpired:
            process.kill()
        raise


def _init(directory, env):
    # Terraform may include a request URL, state path or identity in either stream.
    # Only report a fixed category. Never log the command, raw exception or output.
    remaining = int(env["TERRAFORM_DEADLINE"]) - utc()
    require(remaining > 0, "Backend deadline expired")
    with subprocess.Popen(["bash", "./init-ci.sh"], cwd=directory, env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, stderr=subprocess.PIPE) as child:
        out, err = _communicate(child, timeout=min(110, remaining))
    if child.returncode:
        message = (err + b"\n" + out).lower()
        categories = (
            (b"authorizationpermissionmismatch", "Blob authorization denied"),
            (b"authenticationfailed", "Blob authentication failed"),
            (b"authorizationfailure", "storage network or authorization failure"),
            (b"aadsts", "Entra token exchange failed"),
            (b"githubassertion", "GitHub token request failed"),
            (b"error acquiring the state lock", "initial state lock failed"),
            (b"failed to get existing workspaces", "workspace discovery failed"),
            (b"invalid backend configuration", "invalid backend configuration"),
            (b"invalid subscription id.", "invalid subscription format"),
            (b"missing required setting", "missing backend input"),
            (b"certificate", "TLS validation failed"),
        )
        category = next((label for token, label in categories if token in message), "unclassified")
        print("Backend initialization failure category:", category, flush=True)
        raise ValueError("Backend initialization failed")


def _check_contention(directory, env, key):
    # An apply awaiting input holds the actual Terraform lease. Never approve
    # this process. The separate saved plan below verifies release of the lock.
    log = directory / "pending.log"
    with log.open("xb") as output, subprocess.Popen(
            ["terraform", "apply", "-input=true", "-no-color", "-lock-timeout=0s"],
            stdin=subprocess.PIPE, stdout=output, stderr=subprocess.STDOUT, env=env, cwd=directory) as holder:
        try:
            deadline = time.monotonic() + 40
            while b"Enter a value:" not in log.read_bytes():
                require(holder.poll() is None and time.monotonic() < deadline, "Unable to hold the backend lock")
                time.sleep(0.2)
            with subprocess.Popen(["terraform", "plan", "-no-color", "-input=false", "-lock-timeout=0s"],
                                  cwd=directory, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                  stderr=subprocess.PIPE) as rival:
                _, error = _communicate(rival, timeout=40)
            error = error.decode("utf-8", "replace")
            path = env["TERRAFORM_STATE_CONTAINER_NAME"] + "/" + key
            require(rival.returncode == 1 and "Error acquiring the state lock" in error
                    and re.search(r"Operation:\s+OperationTypeApply\b", error)
                    and re.search(r"(?m)^[ \t]*Path:[ \t]+" + re.escape(path) + r"[ \t\r]*$", error),
                    "Expected contention on the exact drill state")
        finally:
            if holder.poll() is None:
                _communicate(holder, answer=b"no\n", timeout=30)
    require(holder.returncode == 1 and b"Apply cancelled." in log.read_bytes(), "Unexpected lock holder result")


def _apply_output(tf, before, after):
    tf("plan", "-input=false", "-lock-timeout=10s", "-out=drill.plan")
    plan = json.loads(tf("show", "-json", "drill.plan"))
    changes = plan["output_changes"]
    require(plan["applyable"] and plan["complete"] and not plan["errored"]
            and not plan.get("resource_changes") and not plan.get("resource_drift")
            and not plan["planned_values"]["root_module"] and set(changes) == {"drill"}
            and changes["drill"]["actions"] == ["create" if before is None else "delete"]
            and changes["drill"]["before"] == before and changes["drill"]["after"] == after,
            "Expected only the synthetic output change")
    tf("apply", "-input=false", "-lock-timeout=10s", "drill.plan")


def _state(tf, marker):
    state = json.loads(tf("state", "pull"))
    outputs = {"drill": {"type": "string", "value": marker}} if marker else {}
    require(state["version"] == 4 and state["resources"] == [] and state["outputs"] == outputs
            and re.fullmatch(GUID, state["lineage"]) and type(state["serial"]) is int,
            "Unexpected state in the protected backend drill")
    return state["lineage"], state["serial"]


def run_backend(subscription: str, run: str):
    env = _environment(subscription, run)
    print("Verified the protected runner and backend authentication settings.", flush=True)
    for reopen in (False, True):
        with TemporaryDirectory() as temp:
            directory = Path(temp)
            for filename in ("backend.tf", "init-ci.sh"):
                shutil.copyfile(ROOT / filename, directory / filename)
            session = dict(env, HOME=temp)

            def tf(*args):
                return terraform_command("terraform", *args, cwd=directory, env=session, timeout=90)

            print("Checking the pinned Terraform binary.", flush=True)
            require(json.loads(tf("version", "-json"))["terraform_version"] == VERSION, "Unexpected Terraform version")
            print("Reopening the backend." if reopen else "Initializing the backend.", flush=True)
            _init(directory, session)
            print("Backend initialized. Checking workspaces.", flush=True)
            require(tf("workspace", "list", "-no-color").strip() == b"* default", "Unexpected workspace")
            if not reopen:
                print("Writing and reading the synthetic output.", flush=True)
                (directory / "marker.tf").write_text(f'output "drill" {{ value = "{run}" }}\n', encoding="utf-8")
                _apply_output(tf, None, run)
                lineage, serial = _state(tf, run)
            else:
                require(_state(tf, run) == (lineage, serial), "Reopened a different state")
                print("Verified the reopened state. Testing lock contention.", flush=True)
                _check_contention(directory, session, f"route66/{subscription}/{run}.tfstate")
                print("Verified lock contention. Removing the synthetic output.", flush=True)
                _apply_output(tf, run, None)
                final, revision = _state(tf, None)
                require(final == lineage and revision > serial, "Empty state was not persisted")
