"""Manage one temporary deployment at a time. Only run on the trusted checkout."""

import json
import os
import re
import signal
import subprocess
import sys
import time
from pathlib import Path
from tempfile import TemporaryDirectory

import azure_access
from azure_plan import ADDRESSES, API_VERSIONS, SQL_SETTINGS, endpoints, validate_plan, validate_sql
from azure_scope import (DEPLOYMENT, NUMBER, REPOSITORY, SHA, Scope, capture, github, require,
                         setting, timestamp, utc)

ACTIVE = "records/active.json"
TTL = 7200
TF_FILES = ("backend.tf", "main.tf", "outputs.tf", "providers.tf", "variables.tf", "versions.tf",
            ".terraform.lock.hcl", "init-ci.sh")


def deployment_id():
    return "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", NUMBER)


def trusted_commit():
    # An annotated tag's object ID is not the commit checked out by Actions.
    revision = setting("GITHUB_SHA", SHA)
    if os.environ["GITHUB_EVENT_NAME"] == "push":
        revision = capture("git", "rev-parse", revision + "^{commit}").decode().strip()
        require(re.fullmatch(SHA, revision), "Invalid tag commit")
    return revision


def new_record(scope, operation="apply"):
    deployment = deployment_id()
    trusted = trusted_commit()
    created = utc()
    record = dict(
        deployment=deployment, repository=REPOSITORY, repository_id=scope.repo_id,
        pr=setting("PR_NUMBER", "0|" + NUMBER), head=setting("HEAD_SHA", SHA),
        base=setting("BASE_SHA", SHA), candidate=setting("CANDIDATE_SHA", SHA), trusted=trusted,
        location=scope.region, resources=scope.targets(deployment), fingerprint=scope.fingerprint,
        operation=operation, tenant_id=scope.tenant, sql_admin_id=os.environ["AZURE_SQL_ADMIN_ID"].lower(),
        sql_admin_login=os.environ["AZURE_SQL_ADMIN_LOGIN"],
        sql_setup_ipv4=os.environ["AZURE_SQL_SETUP_IPV4"], sql_test_ipv4=os.environ["AZURE_SQL_TEST_IPV4"],
        created=created, expires=created + TTL, phase="reserved", apply_started=False, lineage=None)
    validate_record(scope, record, deployment)
    return record


def validate_record(scope, record, deployment):
    validate_sql(record)
    require(re.fullmatch(DEPLOYMENT, deployment) and record["deployment"] == deployment and
            record["operation"] in ("apply", "provision", "plan") and record["tenant_id"] == scope.tenant and
            type(record["apply_started"]) is bool and
            (not record["apply_started"] or (record["operation"] != "plan" and record["phase"] != "reserved")) and
            (record["apply_started"] or record["phase"] not in ("applying", "ready")) and
            record["repository"] == REPOSITORY and record["repository_id"] == scope.repo_id and
            record["resources"] == scope.targets(deployment) and record["location"] == scope.region and
            record["fingerprint"] == scope.fingerprint and record["expires"] == record["created"] + TTL and
            re.fullmatch("0|" + NUMBER, record["pr"]) and
            all(re.fullmatch(SHA, record[key]) for key in ("trusted", "head", "base", "candidate")) and
            record["phase"] in ("reserved", "applying", "ready", "destroying", "clean"),
            "Run record does not match the approved scope")


def check_state(record, state):
    if state is None:
        require(record["lineage"] is None, "Original state is missing")
        return set()
    require(state["version"] == 4 and state["lineage"] and record["lineage"] in (None, state["lineage"]),
            "Wrong state lineage")
    approved = endpoints(record["resources"])
    for name, output in state.get("outputs", {}).items():
        require(name in approved and output["value"] == approved[name], "Unexpected state output")
    owned = set()
    for item in state["resources"]:
        address = item["type"] + "." + item["name"]
        require(not item.get("module"), "Unexpected module in state")
        if item["mode"] == "data" and address == "azurerm_resource_group.tests":
            continue
        key = next((key for key, value in ADDRESSES.items() if value == address), None)
        require(item["mode"] == "managed" and key and key not in owned and len(item["instances"]) == 1,
                "Unknown, duplicate or legacy resource in state")
        instance = item["instances"][0]
        require(not instance.get("deposed") and "index_key" not in instance and
                instance["attributes"]["id"].lower() == record["resources"][key].lower(),
                "State owns an unexpected target")
        owned.add(key)
    return owned


def variables(scope, record):
    return dict(subscription_id=scope.subscription, resource_group=scope.group, location=scope.region,
                deployment_id=record["deployment"], pr_number=record["pr"], revision=record["candidate"],
                created_at=timestamp(record["created"]), expires_at=timestamp(record["expires"]),
                **{key: record[key] for key in SQL_SETTINGS})


def terraform_command(*args, cwd, env, timeout):
    # Reserve shutdown time inside the 30-minute job, including time already spent waiting for a runner.
    remaining = int(env["TERRAFORM_DEADLINE"]) - utc()
    require(remaining > 0, "Insufficient job time to start Terraform")
    with subprocess.Popen(args, cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL) as process:
        try:
            output, _ = process.communicate(timeout=min(timeout, remaining))
        except subprocess.TimeoutExpired:
            # One interrupt lets Terraform finish in-flight changes, persist state and release its Blob lease.
            process.send_signal(signal.SIGINT)
            try:
                process.communicate(timeout=120)
            except subprocess.TimeoutExpired:
                process.kill()
            raise
        if process.returncode:
            raise subprocess.CalledProcessError(process.returncode, args[0])
        return output


class Terraform:
    def __init__(self, scope, record, directory):
        self.directory = Path(directory)
        self.variables = variables(scope, record)
        self.env = dict(os.environ, DEPLOYMENT_ID=record["deployment"], TF_INPUT="false", TF_IN_AUTOMATION="true")
        self.env.update({"TF_VAR_" + key: value for key, value in self.variables.items()})
        # Recovery on a later main must still use the original, previously trusted root and provider lock.
        trusted = record["trusted"]
        capture("git", "merge-base", "--is-ancestor", trusted, "HEAD")
        for filename in TF_FILES:
            data = capture("git", "show", f"{trusted}:deploy/azure/terraform/{filename}")
            (self.directory / filename).write_bytes(data)
        terraform_command("bash", "./init-ci.sh", cwd=self.directory, env=self.env, timeout=240)
        self.run("validate", "-no-color")

    def run(self, *args):
        return terraform_command("terraform", *args, cwd=self.directory, env=self.env, timeout=780)

    def plan(self, mode):
        args = ["-destroy"] if mode == "destroy" else []
        self.run("plan", *args, "-input=false", "-lock-timeout=90s", "-out=tfplan")
        plan = json.loads(self.run("show", "-json", "tfplan"))
        return validate_plan(plan, mode, self.variables)

    def apply(self):
        self.run("apply", "-input=false", "-lock-timeout=90s", "tfplan")

    def endpoints(self, record):
        data = json.loads(self.run("output", "-json"))
        values = {key: item["value"] for key, item in data.items()}
        require(values == endpoints(record["resources"]), "Unexpected Terraform output")
        return values


class Deployment:
    def __init__(self, scope):
        self.scope = scope
        self.record, self.version = scope.read(ACTIVE)
        if self.version:
            validate_record(scope, self.record, self.record["deployment"])

    def save(self, phase):
        if phase == "applying":
            self.record["apply_started"] = True
        self.record["phase"] = phase
        self.version = self.scope.write(ACTIVE, self.record, self.version)

    def state(self):
        state, _ = self.scope.read(self.record["deployment"] + ".tfstate")
        owned = check_state(self.record, state)
        if state and not self.record["lineage"]:
            self.record["lineage"] = state["lineage"]
            self.save(self.record["phase"])
        return owned

    def reserve(self, mode="apply"):
        require(not self.record or self.record["phase"] == "clean", "Recover the outstanding deployment first")
        if self.record:
            self.verify_clean(self.record)
        if mode != "plan":
            azure_access.prepare_settings(self.scope, deployment_id())
        record = new_record(self.scope, mode)
        for key in (record["deployment"] + ".tfstate", "records/" + record["deployment"] + ".json"):
            require(self.scope.read(key)[1] is None, "Deployment ID already used")
        require(not self.scope.inventory(record), "The test group must be empty")
        self.record = record
        self.save("reserved")

    def create(self, mode, directory):
        self.reserve(mode)
        record = self.record
        tf = Terraform(self.scope, record, directory)
        require(not self.state(), "Expected fresh state")
        changes = tf.plan("create")
        require(changes == set(ADDRESSES) and not self.state() and not self.scope.inventory(record),
                "Unexpected changes or ownership before apply")
        if mode == "plan":
            self.finish()
            return
        if record["pr"] != "0":
            capture(sys.executable, "-B", "build/azure_pr.py", "recheck", timeout=150)
        azure_access.before_apply(record)
        require(utc() < record["created"] + 1800, "Stale provisioning request")
        self.save("applying")
        tf.apply()
        require(self.state() == changes and self.scope.inventory(record, complete=True) == changes,
                "Incomplete provisioning")
        self.scope.verify_services(record)
        targets = tf.endpoints(record)
        self.save("ready")
        if mode == "provision":
            azure_access.authorize(record, targets)

    def finish(self):
        require(not self.state() and not self.scope.inventory(self.record), "Deployment still owns resources")
        azure_access.verify_clean(self.record)
        key = "records/" + self.record["deployment"] + ".json"
        final = dict(self.record, phase="clean")
        previous, version = self.scope.read(key)
        if version:
            require(previous == final, "Conflicting deployment history")
        else:
            self.scope.write(key, final)
        self.save("clean")

    def verify_clean(self, record):
        # A late Azure operation can outlive the runner that reported an empty state.
        azure_access.verify_clean(record)
        state, _ = self.scope.read(record["deployment"] + ".tfstate")
        require(not check_state(record, state) and not self.scope.inventory(record),
                "Completed deployment has outstanding resources")

    def recover(self, mode, directory):
        record = self.record
        if mode == "sweep":
            if not record:
                # A missing or moved backend must not hide a billable orphan.
                resources = self.scope.management(self.scope.group_id + "/resources", "2021-04-01")
                require(not resources["value"] and not resources.get("nextLink"), "Unrecorded workload in test group")
                azure_access.verify_clean(None)
                return
            if record["phase"] != "clean" and utc() < record["expires"]:
                return
        else:
            target = setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT)
            if mode == "cleanup":
                require(target.split("-")[1] == os.environ["GITHUB_RUN_ID"], "Unexpected cleanup run")
            if not record or record["deployment"] != target:
                history, _ = self.scope.read("records/" + target + ".json")
                if history:
                    validate_record(self.scope, history, target)
                    require(history["phase"] == "clean", "Missing cleanup evidence")
                    require(not record or record["phase"] == "clean", "Another deployment is active")
                    self.verify_clean(history)
                    return
                # No record could mean a failed reservation or a different backend. Neither proves teardown.
                raise ValueError("Missing original deployment record")
        if record["phase"] == "clean":
            self.verify_clean(record)
            if mode == "sweep":
                # A new bootstrap may have failed before reserving its Azure record.
                azure_access.verify_clean(None)
            return
        if mode in ("destroy", "sweep"):
            run_id = record["deployment"].split("-")[1]
            run = github("actions/runs/" + run_id)
            require(str(run["id"]) == run_id and str(run["repository"]["id"]) == self.scope.repo_id
                    and run["head_sha"] == record["trusted"] and run["status"] == "completed",
                    "Original workflow revision is unknown or the run is still active")
        else:
            require(record["trusted"] == trusted_commit() and
                    record["candidate"] == os.environ["CANDIDATE_SHA"], "Wrong cleanup revision")
        # Revoke data access even when a backend lease or inventory drift prevents deletion.
        # Persist whether apply ever started so a cleanup retry cannot import a collision.
        self.save("destroying")
        azure_access.revoke(record)
        owned = self.state()
        found = self.scope.inventory(record)
        if not owned and not found:
            self.finish()
            return
        require(record["apply_started"], "Unexpected resources before apply")
        tf = Terraform(self.scope, record, directory)
        for attempt in range(3):
            try:
                # Import only missing state entries for exact, tagged targets after a partial apply.
                found = self.scope.inventory(record)
                owned = self.state()
                for key, address in ADDRESSES.items():
                    if key in found - owned:
                        resource_id = record["resources"][key]
                        if key in API_VERSIONS:
                            resource_id += "?api-version=" + API_VERSIONS[key]
                        tf.run("import", "-input=false", "-lock-timeout=90s", address, resource_id)
                owned = self.state()
                changes = tf.plan("destroy")
                require(changes <= owned and self.scope.inventory(record) <= changes, "Unsafe deletion target")
                self.save("destroying")
                tf.apply()
                for _ in range(18):
                    if not self.scope.inventory(record) and not self.state():
                        self.finish()
                        return
                    time.sleep(10)
            except (OSError, subprocess.SubprocessError):
                if attempt == 2:
                    raise
            time.sleep(15)
        raise ValueError("Resource absence was not confirmed")


def main(mode):
    require(mode in ("plan", "apply", "provision", "cleanup", "destroy", "sweep"), "Unknown operation")
    event, ref = os.environ["GITHUB_EVENT_NAME"], os.environ["GITHUB_REF"]
    manual = event == "workflow_dispatch" and ref == "refs/heads/main"
    live = mode in ("provision", "cleanup")
    require(manual or (mode == "sweep" and event == "schedule" and ref == "refs/heads/main") or
            (live and ((event == "workflow_run" and ref == "refs/heads/main") or
                       (event == "push" and ref.startswith("refs/tags/v")))), "Unexpected Azure event")
    if mode in ("apply", "destroy"):
        require(os.environ["CONFIRMATION"] == mode.upper(), "Confirmation mismatch")
    scope = Scope()
    scope.verify()
    with TemporaryDirectory() as directory:
        deployment = Deployment(scope)
        if mode in ("plan", "apply", "provision"):
            require(setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT) == deployment_id(),
                    "Restart the full workflow to request a new deployment")
            require(os.environ["AZURE_ENABLED"] == "true", "New deployments are disabled")
            require((event == "workflow_run") == (os.environ["PR_NUMBER"] != "0"), "Unexpected PR mode")
            deployment.create(mode, directory)
        else:
            deployment.recover(mode, directory)
    print("Verified Azure operation", mode)


if __name__ == "__main__":
    try:
        main(sys.argv[1])
    except Exception:
        # SDK, provider and API exceptions can contain state, SAS URLs or credentials.
        sys.exit("::error::Azure operation failed. Check scope, active record, lease and deployment ownership. "
                 "Treat unverified teardown as billable and follow the recovery guide.")
