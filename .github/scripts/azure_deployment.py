"""Manage one temporary deployment at a time. Only run on the trusted checkout."""

import hashlib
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
import azure_aci
from azure_access import CLOCK_MARGIN, MAX_LIFETIME
from azure_plan import ADDRESSES, API_VERSIONS, LOCATION, endpoints, validate_plan
from azure_scope import (DEPLOYMENT, NUMBER, REPOSITORY, SHA, Scope, capture, github, require,
                         release_label, setting, timestamp, utc)

ACTIVE = "records/active.json"
TTL = 7200
ISSUANCE_WINDOW = 600
GUARD_DURATION = ISSUANCE_WINDOW + MAX_LIFETIME + CLOCK_MARGIN
PREVIOUS_GUARD_DURATION = ISSUANCE_WINDOW + 7200 + CLOCK_MARGIN
TF_FILES = ("backend.tf", "main.tf", "outputs.tf", "providers.tf", "variables.tf", "versions.tf",
            ".terraform.lock.hcl", "init-ci.sh")


class PriorGrantActive(ValueError):
    """A previous clean deployment still owns the identity reuse window."""


def deployment_id():
    return "ci-" + setting("GITHUB_RUN_ID", NUMBER) + "-" + setting("GITHUB_RUN_ATTEMPT", NUMBER)


def trusted_commit():
    # An annotated tag's object ID is not the commit checked out by Actions.
    revision = setting("GITHUB_SHA", SHA)
    if os.environ["GITHUB_EVENT_NAME"] == "push":
        revision = capture("git", "rev-parse", revision + "^{commit}").decode().strip()
        require(re.fullmatch(SHA, revision), "Invalid tag commit")
    return revision


def new_record(scope):
    deployment = deployment_id()
    trusted = trusted_commit()
    created = utc()
    release = release_label()
    # Only admission reads the requested region. Recovery must survive a changed or missing setting.
    location = setting("AZURE_TEST_LOCATION", LOCATION)
    record = dict(
        deployment=deployment, repository=REPOSITORY, repository_id=scope.repo_id,
        candidate=setting("CANDIDATE_SHA", SHA), trusted=trusted,
        location=location, resources=scope.targets(deployment, release), fingerprint=scope.fingerprint_for(location),
        release=release, naming=2, reuse_after=0, tenant_id=scope.tenant,
        created=created, expires=created + TTL, phase="reserved", apply_started=False, lineage=None)
    validate_record(scope, record, deployment)
    return record


def guard_duration(record):
    # Only completed history may use the previous, disjoint two-hour token window.
    # Never reinterpret the start time of an old guard using the longer duration.
    if record["phase"] == "clean" and record["reuse_after"] <= record["expires"] + PREVIOUS_GUARD_DURATION:
        return PREVIOUS_GUARD_DURATION
    return GUARD_DURATION


def validate_record(scope, record, deployment):
    expected = scope.targets(deployment, record["release"]).copy()
    if record["naming"] == 1:
        # Prior deployments must be drained under their original controller. Accept
        # only completed history, preserving the exact old guard and state lineage.
        require(record["phase"] == "clean", "Recover managed SQL with the prior workflow first")
        server = expected.pop("aci").replace("Microsoft.ContainerInstance/containerGroups/route66-aci-",
                                             "Microsoft.Sql/servers/route66-sql-")
        expected.update(sql_server=server, sql_database=server + "/databases/route66_tests",
                        setup_firewall=server + "/firewallRules/route66-setup",
                        test_firewall=server + "/firewallRules/route66-test")
    require(re.fullmatch(DEPLOYMENT, deployment) and record["deployment"] == deployment and
            type(record["naming"]) is int and record["naming"] in (1, 2) and type(record["reuse_after"]) is int and
            (record["reuse_after"] == 0 or
             (record["apply_started"] and record["created"] + guard_duration(record) <= record["reuse_after"]
              <= record["expires"] + guard_duration(record))) and
            (record["phase"] != "ready" or record["reuse_after"] > 0) and
            record["tenant_id"] == scope.tenant and
            type(record["apply_started"]) is bool and
            (not record["apply_started"] or record["phase"] != "reserved") and
            (record["apply_started"] or record["phase"] not in ("applying", "ready")) and
            record["repository"] == REPOSITORY and record["repository_id"] == scope.repo_id and
            record["resources"] == expected and
            record["fingerprint"] == scope.fingerprint_for(record["location"]) and
            record["expires"] == record["created"] + TTL and
            re.fullmatch(SHA, record["trusted"]) and record["candidate"] == record["trusted"] and
            record["phase"] in ("reserved", "applying", "ready", "destroying", "clean"),
            "Run record does not match the approved scope")


def check_state(record, state):
    if state is None:
        require(record["lineage"] is None, "Original state is missing")
        return set()
    require(state["version"] == 4 and state["lineage"] and record["lineage"] in (None, state["lineage"]),
            "Wrong state lineage")
    approved = endpoints(record["resources"]) if record["naming"] == 2 else {}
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
    return dict(subscription_id=scope.subscription, resource_group=scope.group, location=record["location"],
                deployment_id=record["deployment"], release=record["release"], revision=record["candidate"],
                created_at=timestamp(record["created"]), expires_at=timestamp(record["expires"]),
                tenant_id=scope.tenant)


def terraform_failure(args, stderr):
    """Emit only fixed labels. Provider text can contain credentials and private resource IDs."""
    command = next((name for name in ("validate", "plan", "apply", "import", "show", "output")
                    if args[:2] == ("terraform", name)), "initialization")
    target = next((key for key, address in ADDRESSES.items() if address.encode() in stderr), "unknown target")
    codes = ("AuthorizationFailed", "ProvisioningDisabled", "RequestDisallowedByPolicy",
             "SubscriptionDoesNotHaveAccessToServer", "RegionDoesNotAllowProvisioning",
             "MissingSubscriptionRegistration", "OperationInProgress", "Conflict", "TooManyRequests")
    code = next((value for value in codes if value.encode() in stderr), "unclassified failure")
    return f"Terraform {command} failed ({target}, {code})."


def terraform_command(*args, cwd, env, timeout):
    # Reserve shutdown time inside the 30-minute job, including time already spent waiting for a runner.
    remaining = int(env["TERRAFORM_DEADLINE"]) - utc()
    require(remaining > 0, "Insufficient job time to start Terraform")
    with subprocess.Popen(args, cwd=cwd, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as process:
        try:
            output, diagnostic = process.communicate(timeout=min(timeout, remaining))
        except subprocess.TimeoutExpired:
            # One interrupt lets Terraform finish in-flight changes, persist state and release its Blob lease.
            process.send_signal(signal.SIGINT)
            try:
                process.communicate(timeout=120)
            except subprocess.TimeoutExpired:
                process.kill()
            raise
        if process.returncode:
            print("::warning::" + terraform_failure(args, diagnostic or b""), flush=True)
            raise subprocess.CalledProcessError(process.returncode, args[0])
        return output


class Terraform:
    def __init__(self, scope, record, directory):
        self.directory = Path(directory)
        self.variables = variables(scope, record)
        self.env = dict(os.environ, DEPLOYMENT_ID=record["deployment"], TF_INPUT="false", TF_IN_AUTOMATION="true")
        for key in ("ROUTE66_AZURE_IDENTITIES", "GH_TOKEN", "ARTIFACT_DIGEST"):
            self.env.pop(key, None)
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


MANUAL_WORKFLOW = ".github/workflows/integration-tests.yml"
RELEASE_WORKFLOW = ".github/workflows/release.yml"


def fresh_manual_run():
    return (os.environ.get("GITHUB_EVENT_NAME") == "workflow_dispatch"
            and os.environ.get("GITHUB_REF") == "refs/heads/main"
            and os.environ.get("GITHUB_REF_PROTECTED") == "true"
            and os.environ.get("GITHUB_WORKFLOW_REF") == f"{REPOSITORY}/{MANUAL_WORKFLOW}@refs/heads/main"
            and os.environ.get("GITHUB_RUN_ATTEMPT") == "1")


def protected_release():
    ref = os.environ.get("GITHUB_REF", "")
    return (os.environ.get("GITHUB_EVENT_NAME") == "push"
            and ref.startswith("refs/tags/v")
            and os.environ.get("GITHUB_REF_PROTECTED") == "true"
            and os.environ.get("GITHUB_WORKFLOW_REF") == f"{REPOSITORY}/{RELEASE_WORKFLOW}@{ref}"
            and release_label() != "manual")


def verify_purge(record):
    _, run_id, attempt = record["deployment"].split("-")
    manual = record["release"] == "manual"
    if run_id == os.environ["GITHUB_RUN_ID"]:
        require(not manual and protected_release() and record["release"] == release_label()
                and int(attempt) < int(setting("GITHUB_RUN_ATTEMPT", NUMBER)),
                "Expected a completed earlier release attempt")
    root = "actions/runs/" + run_id
    # A full tag rerun keeps the run ID. Query the exact completed attempt.
    run = github(root if manual else f"{root}/attempts/{attempt}")
    require(str(run["id"]) == run_id and str(run["repository"]["id"]) == record["repository_id"]
            and run["event"] == ("workflow_dispatch" if manual else "push")
            and run["head_branch"] == ("main" if manual else record["release"])
            and run["path"] == (MANUAL_WORKFLOW if manual else RELEASE_WORKFLOW)
            and run["head_sha"] == record["trusted"]
            and run["status"] == "completed" and str(run["run_attempt"]) == attempt,
            "Previous run is incomplete or mismatched")
    jobs = github(f"{root}/attempts/{attempt}/jobs?per_page=100")
    purge = [job for job in jobs["jobs"] if job["name"] == ("purge" if manual else "test / purge")]
    require(jobs["total_count"] == len(jobs["jobs"]) and len(purge) == 1
            and str(purge[0]["run_id"]) == run_id and str(purge[0]["run_attempt"]) == attempt
            and purge[0]["status"] == "completed" and purge[0]["conclusion"] == "success",
            "Previous handoff purge did not succeed")
    artifacts = github(root + "/artifacts?per_page=100")
    # A release retains verified package archives. Never exempt handoff artifacts.
    allowed = set()
    if not manual and run_id == os.environ["GITHUB_RUN_ID"]:
        # The new attempt's public setup and recipient files may already exist.
        allowed = {f"route66-{run_id}-{os.environ['GITHUB_RUN_ATTEMPT']}-{kind}" for kind in ("setup", "recipient")}
    package = re.compile(r"packages-" + re.escape(record["release"][1:]) + r"-[1-9][0-9]*")
    require(artifacts["total_count"] == len(artifacts["artifacts"])
            and all(item.get("name") in allowed or (not manual and package.fullmatch(item.get("name", "")))
                    for item in artifacts["artifacts"]), "Previous artifacts remain")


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

    @staticmethod
    def guard(record):
        key = f"records/guards/{record['reuse_after']}-{record['deployment']}.json"
        return key, {field: record[field] for field in
                     ("fingerprint", "deployment", "candidate", "release", "reuse_after")}

    def verify_guard(self, record):
        if record["reuse_after"]:
            key, expected = self.guard(record)
            value, etag = self.scope.read(key)
            require(etag and value == expected, "Missing or inconsistent identity reuse evidence")

    def reserve_issuance(self):
        # Write independently before advancing active.json or attempting any exchange.
        # Even if this job dies between writes, the marker name blocks the next run.
        self.record["reuse_after"] = utc() + GUARD_DURATION
        key, value = self.guard(self.record)
        self.scope.write(key, value)
        self.verify_guard(self.record)
        self.save("ready")
        require(self.scope.read(ACTIVE) == (self.record, self.version), "Reservation changed")

    def verified_retry(self, active):
        # Release planning checks both administrators and binds the full attempt.
        if not (fresh_manual_run() or protected_release()):
            return False
        if not self.record["reuse_after"]:
            verify_purge(self.record)
        else:
            require((self.record["reuse_after"], self.record["deployment"]) in active,
                    "Missing current guard")
        for deadline, target in active:
            history, etag = self.scope.read("records/" + target + ".json")
            require(etag and history and history["phase"] == "clean" and history["reuse_after"] == deadline,
                    "Incomplete recovery evidence for retry")
            validate_record(self.scope, history, target)
            if target != self.record["deployment"]:
                require(deadline - guard_duration(history) <= self.record["created"], "Unexpected newer reuse guard")
                self.verify_clean(history)
            verify_purge(history)
        return True

    def reserve(self):
        require(not self.record or self.record["phase"] == "clean", "Recover the outstanding deployment first")
        if self.record:
            self.verify_clean(self.record)
        guards = list(self.scope.reuse_guards())
        deadline = max((value for value, _ in guards), default=0)
        require(not deadline or self.record, "Missing deployment history")
        require(not self.record or self.record["reuse_after"] <= deadline, "Incomplete identity reuse listing")
        now = utc()
        active = [(value, target) for value, target in guards if value > now]
        if active and self.verified_retry(active):
            print("Verified cleanup and handoff purge. Prior tokens may still be valid.", flush=True)
        elif active:
            print("::error::Earlier test grants may still be valid. Retry after " + timestamp(deadline), flush=True)
            # A rolled-back pointer, conflicting marker or retry of the old deployment
            # is not proof that this attempt never opened a reservation.
            require(self.record["reuse_after"] == deadline and self.record["deployment"] != deployment_id(),
                    "Identity reuse blocked by inconsistent history")
            raise PriorGrantActive("Identity reuse blocked")
        azure_access.prepare_settings(self.scope, deployment_id())
        record = new_record(self.scope)
        for key in (record["deployment"] + ".tfstate", "records/" + record["deployment"] + ".json"):
            require(self.scope.read(key)[1] is None, "Deployment ID already used")
        require(not self.scope.inventory(record), "The test group must be empty")
        self.record = record
        self.save("reserved")

    def create(self, directory):
        self.reserve()
        record = self.record
        bundle = azure_aci.build_bundle(Path(directory))
        tf = Terraform(self.scope, record, directory)
        require(not self.state(), "Expected fresh state")
        changes = tf.plan("create")
        require(changes == set(ADDRESSES) and not self.state() and not self.scope.inventory(record),
                "Unexpected changes or ownership before apply")
        azure_access.before_apply(record)
        require(utc() < record["created"] + 1800, "Stale provisioning request")
        self.save("applying")
        print("Applying the checked Terraform plan.", flush=True)
        tf.apply()
        print("Verifying Terraform state and deployed resources.", flush=True)
        require(self.state() == changes and self.scope.inventory(record, complete=True) == changes,
                "Incomplete provisioning")
        print("Verifying Service Bus and Table authentication.", flush=True)
        self.scope.verify_services(record)
        targets = tf.endpoints(record)
        print("Reserving the identity reuse deadline before handoff.", flush=True)
        self.reserve_issuance()
        print("Issuing scoped native test grants.", flush=True)
        azure_access.authorize(record, targets)
        print("Encrypted the native test handoff.", flush=True)
        return bundle

    def run_aci(self, bundle):
        record = self.record
        require(record and record["phase"] == "ready" and record["deployment"] == deployment_id()
                and record["trusted"] == trusted_commit() and record["release"] == release_label()
                and record["candidate"] == os.environ["CANDIDATE_SHA"] and record["lineage"]
                and self.state() == set(ADDRESSES), "Unexpected ACI reservation")
        self.verify_guard(record)
        azure_aci.run(self.scope, record, bundle)

    def finish(self):
        require(not self.state() and not self.scope.inventory(self.record), "Deployment still owns resources")
        require(not self.record["apply_started"] or self.record["lineage"],
                "No persisted Terraform state after an attempted apply")
        self.verify_guard(self.record)
        azure_access.verify_clean(self.record)
        key = "records/" + self.record["deployment"] + ".json"
        final = dict(self.record, phase="clean")
        previous, version = self.scope.read(key)
        if version:
            require(previous == final, "Conflicting deployment history")
        else:
            self.scope.write(key, final)
        self.verify_clean(final)
        self.save("clean")
        require(self.scope.read(ACTIVE) == (final, self.version), "Cleanup record changed")

    def verify_clean(self, record):
        # A late Azure operation can outlive the runner that reported an empty state.
        require(not record["apply_started"] or record["lineage"], "Missing Terraform history")
        self.verify_guard(record)
        history, version = self.scope.read("records/" + record["deployment"] + ".json")
        require(version and history == record, "Missing or inconsistent deployment history")
        azure_access.verify_clean(record)
        state, _ = self.scope.read(record["deployment"] + ".tfstate")
        current = dict(record, resources=self.scope.targets(record["deployment"], record["release"]))
        require(not check_state(record, state) and not self.scope.inventory(current),
                "Completed deployment has outstanding resources")

    def check_recovery(self):
        """Check the empty baseline without entering any recovery or state-writing path."""
        if self.record is not None:
            require(self.record["phase"] == "clean", "Deployment still open")
            self.verify_clean(self.record)
            deadline = max((value for value, _ in self.scope.reuse_guards()), default=0)
            require(deadline >= self.record["reuse_after"], "Incomplete identity reuse listing")
            if deadline > utc():
                print("Prior tokens may remain valid until " + timestamp(deadline), flush=True)
            return
        # A missing or moved backend must not hide a billable orphan.
        resources = self.scope.management(self.scope.group_id + "/resources", "2021-04-01")
        require(not resources["value"] and not resources.get("nextLink"), "Unrecorded workload in test group")
        require(not any(self.scope.reuse_guards()), "Missing deployment history")
        azure_access.verify_clean(None)

    def recover(self, mode, directory):
        record = self.record
        if mode == "sweep":
            if not record:
                self.check_recovery()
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
            return
        if mode in ("destroy", "sweep"):
            run_id = record["deployment"].split("-")[1]
            run = github("actions/runs/" + run_id)
            require(str(run["id"]) == run_id and str(run["repository"]["id"]) == self.scope.repo_id
                    and run["head_sha"] == record["trusted"] and run["status"] == "completed",
                    "Original workflow revision is unknown or the run is still active")
        else:
            require(record["trusted"] == trusted_commit() and record["release"] == release_label() and
                    record["candidate"] == os.environ["CANDIDATE_SHA"], "Wrong cleanup revision")
        # Persist whether apply ever started so a cleanup retry cannot import a collision.
        self.save("destroying")
        owned = self.state()
        found = self.scope.inventory(record)
        if not owned and not found:
            self.finish()
            return
        require(record["apply_started"], "Unexpected resources before apply")
        if "aci" in found:
            azure_aci.remove(self.scope, record)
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
                print("Applying the checked destruction plan.", flush=True)
                tf.apply()
                break
            except (OSError, subprocess.SubprocessError):
                if attempt == 2:
                    raise
            time.sleep(15)
        # ARM can list a deleting namespace while its GET no longer returns a
        # complete resource. Never reimport or reapply after a successful destroy.
        print("Waiting for the workload group to empty after destruction.", flush=True)
        for _ in range(18):
            if not self.scope.listed_ids(record) and not self.scope.inventory(record) and not self.state():
                print("Checking final state, roles and cleanup history.", flush=True)
                self.finish()
                return
            time.sleep(10)
        raise ValueError("Resource absence was not confirmed")


def staged_bundle():
    return Path(os.environ["RUNNER_TEMP"]) / ("route66-aci-" + deployment_id()) / "suite.tar.gz"


def stage_bundle(source):
    path = staged_bundle()
    path.parent.mkdir(mode=0o700)
    source.rename(path)
    with path.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        output.write(f"bundle={digest}\n")


def checked_bundle():
    path = staged_bundle()
    require(not path.is_symlink() and path.is_file() and path.stat().st_nlink == 1, "Invalid staged bundle")
    with path.open("rb") as stream:
        require(hashlib.file_digest(stream, "sha256").hexdigest() == setting("ACI_DIGEST", "[a-f0-9]{64}"),
                "Staged bundle changed")
    return path


def main(mode):
    require(mode in ("provision", "aci", "cleanup", "destroy", "sweep", "check"), "Unknown operation")
    event, ref = os.environ["GITHUB_EVENT_NAME"], os.environ["GITHUB_REF"]
    manual = event == "workflow_dispatch" and ref == "refs/heads/main"
    live = mode in ("provision", "aci", "cleanup")
    require(manual or (mode == "sweep" and event == "schedule" and ref == "refs/heads/main") or
            (live and event == "push" and ref.startswith("refs/tags/v")), "Unexpected Azure event")
    release_label()
    if mode == "check":
        require(manual and not os.environ.get("ORIGINAL_DEPLOYMENT") and not os.environ.get("CONFIRMATION"),
                "Check recovery accepts no destroy inputs")
    if mode == "destroy":
        require(os.environ["CONFIRMATION"] == mode.upper(), "Confirmation mismatch")
    scope = Scope()
    scope.verify()
    with TemporaryDirectory(dir=os.environ.get("RUNNER_TEMP")) as directory:
        deployment = Deployment(scope)
        if mode == "check":
            deployment.check_recovery()
            if os.environ.get("CHECK_EXCHANGES") == "true":
                azure_access.check_exchanges(scope)
        elif mode == "aci":
            require(setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT) == deployment_id(), "Wrong ACI attempt")
            deployment.run_aci(checked_bundle())
        elif mode == "provision":
            require(setting("ORIGINAL_DEPLOYMENT", DEPLOYMENT) == deployment_id(),
                    "Restart the full workflow to request a new deployment")
            require(os.environ["AZURE_ENABLED"] == "true", "New deployments are disabled")
            try:
                stage_bundle(deployment.create(directory))
            except PriorGrantActive:
                from azure_handoff import defer
                require(setting("CANDIDATE_SHA", SHA) == trusted_commit(), "Untrusted deployment candidate")
                defer()
                with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                    output.write(f"deferred={deployment_id()}\n")
                return
        else:
            deployment.recover(mode, directory)
    print("Verified Azure operation", mode)


if __name__ == "__main__":
    try:
        main(sys.argv[1])
    except Exception:
        # SDK, provider and API exceptions can contain state, SAS URLs or credentials.
        if sys.argv[1:] == ["aci"]:
            sys.exit("::error::ACI validation failed. Check the last reported stage and verify partial cleanup.")
        sys.exit("::error::Azure operation failed. Check scope, active record, lease and deployment ownership. "
                 "Treat unverified teardown as billable and follow the recovery guide.")
