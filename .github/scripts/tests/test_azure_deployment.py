"""Characterise staging, partial failure and cleanup without a real backend or resource."""

import copy
import json
import os
import signal
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import call, patch

import azure_deployment as deploy
import azure_scope
from azure_plan import ADDRESSES, endpoints, tags

GUID = "11111111-1111-1111-1111-111111111111"
SHA = "b" * 40
TARGET = "ci-55-1"
STATE = TARGET + ".tfstate"
SETTINGS = dict(ARM_CLIENT_ID=GUID, ARM_TENANT_ID=GUID, ARM_SUBSCRIPTION_ID=GUID,
                ARM_USE_OIDC="true", ARM_USE_CLI="false", ARM_USE_AZUREAD="true",
                AZURE_TEST_LOCATION="westeurope", AZURE_TEST_RESOURCE_GROUP="tests",
                TERRAFORM_STATE_RESOURCE_GROUP_NAME="persistent", TERRAFORM_STATE_STORAGE_ACCOUNT_NAME="persistent",
                TERRAFORM_STATE_CONTAINER_NAME="backend", GITHUB_REPOSITORY_ID="889549186",
                GITHUB_REPOSITORY_OWNER_ID="52351969",
                GITHUB_REPOSITORY="late4dtrain/route66", GITHUB_SHA=SHA, GITHUB_EVENT_NAME="workflow_dispatch",
                GITHUB_REF="refs/heads/main", GITHUB_RUN_ID="55", GITHUB_RUN_ATTEMPT="1",
                CANDIDATE_SHA=SHA, ORIGINAL_DEPLOYMENT=TARGET,
                AZURE_ENABLED="true", CONFIRMATION="APPLY")


class Storage(azure_scope.Scope):
    def __init__(self):
        super().__init__()
        self.data = {}
        self.etags = {}
        self.found = set()

    def reopen(self):
        # A new runner reads its own settings and the previous run's persisted evidence.
        changed = Storage()
        changed.data = copy.deepcopy(self.data)
        changed.etags = self.etags.copy()
        changed.found = self.found.copy()
        return changed

    def read(self, key):
        return copy.deepcopy(self.data.get(key)), self.etags.get(key)

    def write(self, key, record, etag=None):
        if self.etags.get(key) != etag:
            raise ValueError("Conflict")
        self.data[key] = copy.deepcopy(record)
        self.etags[key] = (etag or 0) + 1
        return self.etags[key]

    def reuse_guards(self):
        for key in self.data:
            if key.startswith("records/guards/"):
                when, deployment = key.split("/")[-1][:-5].split("-", 1)
                yield int(when), deployment

    def inventory(self, record, *, complete=False):
        return self.found.copy()

    def listed_ids(self, record):
        return {record["resources"][key].lower() for key in self.found}

    def persist(self, *resources):
        ids = self.data[deploy.ACTIVE]["resources"]
        items = []
        for key in resources:
            kind, name = ADDRESSES[key].split(".")
            items.append(dict(mode="managed", type=kind, name=name, instances=[dict(attributes=dict(id=ids[key]))]))
        self.write(STATE, dict(version=4, lineage="example", resources=items), self.etags.get(STATE))
        self.found = set(resources)


class TerraformTimeoutTests(unittest.TestCase):
    def test_failure_emits_only_allowlisted_labels_and_preserves_the_exit_code(self):
        for detail, label in (
                (b"azapi_resource.storage for private-value: AuthorizationFailed",
                 "storage, AuthorizationFailed"),
                (b"private-value with azapi_resource.namespace: ProvisioningDisabled",
                 "namespace, ProvisioningDisabled"),
                (b"private-value\n::error::sensitive", "unknown target, unclassified failure")):
            with self.subTest(label=label), patch.object(subprocess, "Popen") as popen, \
                    patch.object(deploy, "utc", return_value=100), patch("builtins.print") as log:
                process = popen.return_value.__enter__.return_value
                process.communicate.return_value = b"private stdout", detail
                process.returncode = 1
                with self.assertRaises(subprocess.CalledProcessError) as failure:
                    deploy.terraform_command("terraform", "apply", cwd=".", env={"TERRAFORM_DEADLINE": "145"}, timeout=780)
                self.assertEqual(1, failure.exception.returncode)
                self.assertIsNone(failure.exception.stderr)
                log.assert_called_once_with(f"::warning::Terraform apply failed ({label}).", flush=True)

    def test_timeout_allows_a_single_graceful_shutdown_before_forced_termination(self):
        for hung in (False, True):
            timeout = subprocess.TimeoutExpired("terraform", 45)
            with self.subTest(hung=hung), patch.object(subprocess, "Popen") as popen, patch.object(deploy, "utc", return_value=100):
                process = popen.return_value.__enter__.return_value
                process.communicate.side_effect = [timeout, timeout if hung else (b"", None)]
                with self.assertRaises(subprocess.TimeoutExpired):
                    deploy.terraform_command("terraform", "apply", cwd=".", env={"TERRAFORM_DEADLINE": "145"}, timeout=780)
                process.send_signal.assert_called_once_with(signal.SIGINT)
                self.assertEqual([45, 120], [c.kwargs["timeout"] for c in process.communicate.call_args_list])
                self.assertEqual(int(hung), process.kill.call_count)

    def test_elapsed_job_budget_prevents_starting_another_apply(self):
        with patch.object(subprocess, "Popen") as popen:
            with self.assertRaises(ValueError):
                deploy.terraform_command("terraform", "apply", cwd=".", env={"TERRAFORM_DEADLINE": "1"}, timeout=780)
            popen.assert_not_called()


class DeploymentTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, SETTINGS))
        self.enterContext(patch("builtins.print"))
        self.scope = Storage()
        self.aci = self.enterContext(patch.object(deploy, "azure_aci", autospec=True))
        self.access = self.enterContext(patch.object(deploy, "azure_access", autospec=True))
        self.verify = self.enterContext(patch.object(self.scope, "verify_services"))
        self.deployment = deploy.Deployment(self.scope)
        self.tf = self.enterContext(patch.object(deploy, "Terraform")).return_value
        self.tf.endpoints.side_effect = lambda record: endpoints(record["resources"])
        self.enterContext(patch.object(deploy.time, "sleep"))
        self.tf.plan.return_value = set(ADDRESSES)
        self.tf.apply.side_effect = lambda: self.scope.persist(*ADDRESSES)

    def test_forbidden_events_cannot_open_the_backend_or_provision(self):
        for event in ("workflow_run", "pull_request", "pull_request_target", "push"):
            with self.subTest(event=event), patch.dict(os.environ, GITHUB_EVENT_NAME=event), \
                    patch.object(deploy, "Scope") as scope:
                for operation in ("provision", "apply", "plan", "cleanup"):
                    with self.assertRaises(ValueError):
                        deploy.main(operation)
                scope.assert_not_called()

    def test_deployment_must_match_the_trusted_commit(self):
        with patch.dict(os.environ, CANDIDATE_SHA="a" * 40), self.assertRaises(ValueError):
            deploy.new_record(self.scope)
        with patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/v1.0.0", GITHUB_SHA="a" * 40), \
                patch.object(deploy, "capture", return_value=SHA.encode()):
            self.assertEqual(SHA, deploy.new_record(self.scope)["candidate"])

    def test_approved_target_and_occupied_state(self):
        self.assertEqual(self.scope.prefix, f"/backend/route66/{GUID}/")
        for key, value in (("ARM_USE_CLI", "true"), ("ARM_USE_AZUREAD", "false"), ("ARM_USE_OIDC", "false"),
                           ("GITHUB_REPOSITORY_OWNER_ID", "52351970"), ("GITHUB_REPOSITORY_ID", "889549187"),
                           ("TERRAFORM_STATE_CONTAINER_NAME", "bad--container"),
                           ("AZURE_TEST_RESOURCE_GROUP", "PERSISTENT"), ("TERRAFORM_STATE_STORAGE_ACCOUNT_NAME", "a.b")):
            with patch.dict(os.environ, {key: value}), self.assertRaises(ValueError):
                azure_scope.Scope()
        self.scope.write(STATE, None)
        with self.assertRaises(ValueError):
            self.deployment.reserve()
        self.assertNotIn(deploy.ACTIVE, self.scope.data)

    def test_reservation_is_exclusive_even_if_both_runners_started_with_an_empty_container(self):
        other = deploy.Deployment(self.scope)
        self.deployment.reserve()
        with patch.dict(os.environ, GITHUB_RUN_ID="56"), self.assertRaises(ValueError):
            other.reserve()
        with self.assertRaises(ValueError):
            deploy.Deployment(self.scope).reserve()

    def test_no_standalone_azure_plan_or_apply(self):
        for operation in ("plan", "apply"):
            with self.assertRaisesRegex(ValueError, "Unknown operation"):
                deploy.main(operation)
        self.tf.apply.assert_not_called()
        self.access.prepare_settings.assert_not_called()

    def test_closed_history_preserves_previous_window_but_new_issuance_requires_full_day(self):
        self.deployment.create(".")
        record = self.deployment.record
        self.assertEqual(87300, deploy.GUARD_DURATION)
        old = record | dict(reuse_after=record["created"] + 8100)
        with self.assertRaises(ValueError):
            deploy.validate_record(self.scope, old, TARGET)
        closed = old | dict(phase="clean")
        deploy.validate_record(self.scope, closed, TARGET)
        self.assertEqual(8100, deploy.guard_duration(closed))
        for seconds in (8099, 15301, 87299):
            with self.subTest(seconds=seconds), self.assertRaises(ValueError):
                deploy.validate_record(self.scope, closed | dict(reuse_after=record["created"] + seconds), TARGET)

    def test_cleanup_does_not_wait_for_expiry_but_next_run_must(self):
        self.deployment.create(".")
        record = self.deployment.record
        key, guard = self.deployment.guard(record)
        self.assertEqual(guard, self.scope.data[key])
        self.assertGreaterEqual(record["reuse_after"], record["created"] + deploy.GUARD_DURATION)
        self.tf.apply.side_effect = lambda: self.scope.persist()
        self.deployment.recover("cleanup", ".")
        self.assertEqual("clean", record["phase"])
        self.assertEqual(guard, self.scope.data[key])
        with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"), patch.object(deploy, "utc") as now:
            now.return_value = record["reuse_after"] - 1
            with self.assertRaisesRegex(ValueError, "reuse blocked"):
                deploy.Deployment(self.scope).reserve()
            now.return_value += 1
            deploy.Deployment(self.scope).reserve()
        self.assertEqual("ci-55-2", self.scope.data[deploy.ACTIVE]["deployment"])

    def manual_retry_fixture(self):
        self.deployment.create(".")
        self.tf.apply.side_effect = lambda: self.scope.persist()
        self.deployment.recover("cleanup", ".")
        self.enterContext(patch.dict(os.environ, GITHUB_RUN_ID="56", ORIGINAL_DEPLOYMENT="ci-56-1",
            GITHUB_REF_PROTECTED="true",
            GITHUB_WORKFLOW_REF=f"{deploy.REPOSITORY}/{deploy.MANUAL_WORKFLOW}@refs/heads/main"))
        run = dict(id=55, repository=dict(id=889549186), status="completed", head_sha=SHA,
                   event="workflow_dispatch", head_branch="main", path=deploy.MANUAL_WORKFLOW, run_attempt=1)
        purge = dict(name="purge", run_id=55, run_attempt=1, status="completed", conclusion="success")
        return run, dict(total_count=1, jobs=[purge]), dict(total_count=0, artifacts=[])

    def test_fresh_manual_run_can_start_immediately_after_verified_purge(self):
        responses = self.manual_retry_fixture()
        previous = self.deployment.record
        key, guard = self.deployment.guard(previous)
        with patch.object(deploy, "github", side_effect=responses):
            deploy.Deployment(self.scope).reserve()
        self.assertEqual(guard, self.scope.data[key])
        current = self.scope.data[deploy.ACTIVE]
        self.assertEqual("ci-56-1", current["deployment"])
        self.assertNotEqual(previous["resources"]["namespace"], current["resources"]["namespace"])
        self.assertLess(current["created"], previous["reuse_after"])

    def test_immediate_retry_rejects_unverified_runs_purge_and_remaining_artifacts(self):
        run, jobs, artifacts = self.manual_retry_fixture()
        for bad in (run | dict(head_sha="a" * 40), run | dict(status="in_progress"), run | dict(event="push"),
                    run | dict(run_attempt=2), run | dict(path="other"), run | dict(head_branch="feature")):
            with patch.object(deploy, "github", return_value=bad), self.assertRaises(ValueError):
                deploy.Deployment(self.scope).reserve()
        for changed, remaining in ((dict(total_count=0, jobs=[]), artifacts),
                (jobs | dict(jobs=[jobs["jobs"][0] | dict(conclusion="failure")]), artifacts),
                (jobs, dict(total_count=1, artifacts=[{}]))):
            with patch.object(deploy, "github", side_effect=[run, changed, remaining]), self.assertRaises(ValueError):
                deploy.Deployment(self.scope).reserve()
        self.assertEqual(TARGET, self.scope.data[deploy.ACTIVE]["deployment"])

    def test_release_and_prerelease_start_immediately_after_verified_manual_cleanup(self):
        responses = self.manual_retry_fixture()
        for tag in ("v1.0.0", "v0.0.1-pre.1"):
            ref = "refs/tags/" + tag
            with self.subTest(tag=tag), patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF=ref,
                    GITHUB_WORKFLOW_REF=f"{deploy.REPOSITORY}/{deploy.RELEASE_WORKFLOW}@{ref}"), \
                    patch.object(deploy, "capture", return_value=SHA.encode()), \
                    patch.object(deploy, "github", side_effect=responses):
                scope = self.scope.reopen()
                deploy.Deployment(scope).reserve()
                self.assertEqual(tag, scope.data[deploy.ACTIVE]["release"])
                self.assertLess(scope.data[deploy.ACTIVE]["created"], self.deployment.record["reuse_after"])

    def test_release_rerun_verifies_exact_prior_attempt_and_only_allows_package_and_new_public_artifacts(self):
        run, jobs, _ = self.manual_retry_fixture()
        tag = "v0.0.1-pre.1"
        ref = "refs/tags/" + tag
        record = self.deployment.record | dict(release=tag)
        run.update(event="push", head_branch=tag, path=deploy.RELEASE_WORKFLOW)
        jobs["jobs"][0]["name"] = "test / purge"
        items = [dict(name="packages-0.0.1-pre.1-1"), dict(name="route66-55-2-setup")]
        with patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF=ref, GITHUB_RUN_ID="55",
                        GITHUB_RUN_ATTEMPT="2", GITHUB_WORKFLOW_REF=f"{deploy.REPOSITORY}/{deploy.RELEASE_WORKFLOW}@{ref}"):
            with patch.object(deploy, "github", side_effect=[run, jobs, dict(total_count=2, artifacts=items)]) as api:
                deploy.verify_purge(record)
                self.assertEqual("actions/runs/55/attempts/1", api.call_args_list[0].args[0])
            for item in ("route66-55-1-setup", "route66-55-2-envelope", "packages-1.0.0-1"):
                with patch.object(deploy, "github", side_effect=[run, jobs, dict(total_count=1, artifacts=[dict(name=item)])]), \
                        self.assertRaises(ValueError):
                    deploy.verify_purge(record)
            with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="1"), self.assertRaises(ValueError):
                deploy.verify_purge(record)

    def test_manual_dispatch_does_not_override_missing_cleanup(self):
        self.manual_retry_fixture()
        with patch.object(deploy, "github") as api:
            self.scope.found.add("namespace")
            with self.assertRaises(ValueError):
                deploy.Deployment(self.scope).reserve()
            api.assert_not_called()

    def test_manual_exception_never_applies_to_a_tag_unprotected_main_or_rerun(self):
        self.manual_retry_fixture()
        for changes in (dict(GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/v1.2.3"),
                        dict(GITHUB_REF_PROTECTED="false"), dict(GITHUB_RUN_ATTEMPT="2"),
                        dict(GITHUB_WORKFLOW_REF="other")):
            with patch.dict(os.environ, changes), patch.object(deploy, "github") as api, \
                    self.assertRaises(deploy.PriorGrantActive):
                deploy.Deployment(self.scope).reserve()
            api.assert_not_called()

    def test_changing_region_preserves_the_original_history_and_reuse_deadline(self):
        self.deployment.create(".")
        self.tf.apply.side_effect = lambda: self.scope.persist()
        self.deployment.recover("cleanup", ".")
        original = self.deployment.record
        # Pinned to the West Europe fixture before workload and group regions were separated.
        self.assertEqual("ab72b705ea347ecb25885bd1bca64a6ba4ac7a68f58376d5d368a1095aea790b", original["fingerprint"])
        key, guard = self.deployment.guard(original)
        with patch.dict(os.environ, AZURE_TEST_LOCATION="uksouth", GITHUB_RUN_ID="56", ORIGINAL_DEPLOYMENT="ci-56-1"):
            changed = self.scope.reopen()
            self.assertEqual(self.scope.prefix, changed.prefix)
            deploy.Deployment(changed).check_recovery()
            with patch.object(deploy, "utc", return_value=original["reuse_after"] - 1), \
                    self.assertRaises(deploy.PriorGrantActive):
                deploy.Deployment(changed).reserve()
            self.assertEqual(self.scope.data, changed.data)
            with patch.object(deploy, "utc", return_value=original["reuse_after"]):
                deploy.Deployment(changed).reserve()
            current = changed.data[deploy.ACTIVE]
            self.assertEqual("uksouth", current["location"])
            self.assertEqual("uksouth", deploy.variables(changed, current)["location"])
            self.assertNotEqual(original["fingerprint"], current["fingerprint"])
            self.assertEqual(original, changed.data["records/" + TARGET + ".json"])
            self.assertEqual(guard, changed.data[key])

    def test_sweep_uses_the_recorded_region_even_after_a_bad_setting_change(self):
        self.deployment.create(".")
        run = dict(id=55, repository=dict(id=889549186), status="completed", head_sha=SHA)
        for location in ("uksouth", "invalid region", "", None):
            with self.subTest(location=location), patch.dict(os.environ), \
                    patch.object(deploy, "github", return_value=run), \
                    patch.object(deploy, "utc", return_value=self.deployment.record["expires"]):
                if location is None:
                    del os.environ["AZURE_TEST_LOCATION"]
                else:
                    os.environ["AZURE_TEST_LOCATION"] = location
                changed = self.scope.reopen()
                pending = deploy.Deployment(changed)
                self.assertEqual("westeurope", deploy.variables(changed, pending.record)["location"])
                with self.assertRaisesRegex(ValueError, "Recover the outstanding deployment"):
                    pending.reserve()
                self.tf.apply.side_effect = changed.persist
                pending.recover("sweep", ".")
                self.assertEqual("clean", changed.data[deploy.ACTIVE]["phase"])
                self.assertEqual("westeurope", changed.data[deploy.ACTIVE]["location"])
                deploy.Deployment(changed).check_recovery()

    def test_edited_record_location_is_rejected_even_if_it_matches_the_new_setting(self):
        self.deployment.reserve()
        self.scope.data[deploy.ACTIVE]["location"] = "uksouth"
        with patch.dict(os.environ, AZURE_TEST_LOCATION="uksouth"), self.assertRaises(ValueError):
            deploy.Deployment(self.scope.reopen())
        self.tf.apply.assert_not_called()

    def test_bad_workload_region_cannot_open_a_reservation(self):
        for location in ("UK South", "uksouth/other", ""):
            with self.subTest(location=location), patch.dict(os.environ, AZURE_TEST_LOCATION=location):
                changed = self.scope.reopen()
                with self.assertRaises(ValueError):
                    deploy.Deployment(changed).reserve()
                self.assertFalse(changed.data)

    def test_validated_deadline_defers_only_the_new_attempt_without_reservation(self):
        self.deployment.create(".")
        self.tf.apply.side_effect = lambda: self.scope.persist()
        self.deployment.recover("cleanup", ".")
        original = copy.deepcopy(self.scope.data)
        self.tf.reset_mock()
        self.access.reset_mock()
        output = Path(self.enterContext(tempfile.TemporaryDirectory())) / "output"
        with patch.object(deploy, "Scope", return_value=self.scope), patch.object(self.scope, "verify"), \
                patch.dict(os.environ, GITHUB_OUTPUT=str(output)), patch("azure_handoff.defer") as defer:
            # Replaying the same attempt is never a deferral.
            with self.assertRaises(ValueError):
                deploy.main("provision")
            defer.assert_not_called()
            self.assertFalse(output.exists())
            with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2", ORIGINAL_DEPLOYMENT="ci-55-2"):
                with patch.dict(os.environ, CANDIDATE_SHA="a" * 40), self.assertRaises(ValueError):
                    deploy.main("provision")
                defer.assert_not_called()
                with patch.object(self.scope, "reuse_guards", return_value=[]), self.assertRaises(ValueError):
                    deploy.main("provision")
                defer.assert_not_called()
                defer.side_effect = ValueError("unverified recipient")
                with self.assertRaises(ValueError):
                    deploy.main("provision")
                self.assertFalse(output.exists())
                defer.reset_mock(side_effect=True)
                deploy.main("provision")
                defer.assert_called_once_with()
        self.assertEqual("deferred=ci-55-2\n", output.read_text())
        self.assertEqual(original, self.scope.data)
        self.tf.apply.assert_not_called()
        self.access.authorize.assert_not_called()
        self.access.prepare_settings.assert_not_called()

    def test_failed_exchange_keeps_guard_and_corruption_blocks_sign_off_after_deletion(self):
        self.access.authorize.side_effect = TimeoutError()
        with self.assertRaises(TimeoutError):
            self.deployment.create(".")
        key, _ = self.deployment.guard(self.deployment.record)
        self.scope.data[key]["reuse_after"] = 0
        self.tf.apply.side_effect = lambda: self.scope.persist()
        with self.assertRaisesRegex(ValueError, "reuse evidence"):
            self.deployment.recover("cleanup", ".")
        self.assertFalse(self.scope.found)
        self.assertEqual("destroying", self.scope.data[deploy.ACTIVE]["phase"])

    def test_newer_marker_survives_rollback_and_missing_pointer(self):
        self.deployment.reserve()
        self.deployment.finish()
        key = f"records/guards/{deploy.utc() + 600}-ci-56-1.json"
        self.scope.write(key, {})
        with self.assertRaisesRegex(ValueError, "reuse blocked"):
            deploy.Deployment(self.scope).reserve()
        del self.scope.data[deploy.ACTIVE], self.scope.etags[deploy.ACTIVE]
        with self.assertRaisesRegex(ValueError, "Missing deployment history"):
            deploy.Deployment(self.scope).reserve()

    def test_no_exchange_after_failed_conditional_readback(self):
        read = self.scope.read
        def stale(key):
            return (None, None) if key.startswith("records/guards/") else read(key)
        with patch.object(self.scope, "read", side_effect=stale), self.assertRaisesRegex(ValueError, "reuse evidence"):
            self.deployment.create(".")
        self.access.authorize.assert_not_called()

    def test_recovery_from_main_uses_original_release_targets_and_aci(self):
        tag = "v0.0.1-pre.1"
        with patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/" + tag), \
                patch.object(deploy, "capture", return_value=SHA.encode()):
            self.deployment.create(".")
        record = self.deployment.record
        self.assertEqual(tag, deploy.variables(self.scope, record)["release"])
        self.assertIn(tag.replace(".", "-"), record["resources"]["namespace"])
        for changes in (dict(release="manual"), dict(naming=3), dict(reuse_after=0)):
            with self.assertRaises(ValueError):
                deploy.validate_record(self.scope, record | changes, TARGET)
        self.tf.apply.side_effect = lambda: self.scope.persist()
        run = dict(id=55, repository=dict(id=889549186), status="completed", head_sha=SHA)
        with patch.object(deploy, "github", return_value=run):
            deploy.Deployment(self.scope).recover("destroy", ".")
        self.assertEqual(tag, self.scope.data[deploy.ACTIVE]["release"])
        self.assertFalse(self.scope.found)

    def test_empty_group_without_any_state_after_apply_cannot_be_certified_clean(self):
        self.deployment.reserve()
        self.deployment.save("applying")
        with self.assertRaisesRegex(ValueError, "No persisted Terraform state"):
            self.deployment.recover("cleanup", ".")
        self.assertEqual("destroying", self.scope.data[deploy.ACTIVE]["phase"])
        self.assertNotIn("records/" + TARGET + ".json", self.scope.data)

    def test_state_client_never_opens_administrator_keys_or_unrelated_paths(self):
        scope = azure_scope.Scope()
        with patch.object(scope, "request") as request:
            for key in (f"route66-admin/{GUID}/bootstrap.tfstate", "../access-main.tfstate",
                        "records/../../route66-admin/other", "records/guards/0-unknown.json"):
                with self.assertRaises(ValueError):
                    scope.read(key)
                with self.assertRaises(ValueError):
                    scope.write(key, {})
            request.assert_not_called()

    def test_guard_listing_scopes_every_page_and_rejects_unknown_items(self):
        scope = azure_scope.Scope()
        prefix = f"route66/{GUID}/records/guards/"
        def page(name, marker=""):
            return (f"<EnumerationResults><Prefix>{prefix}</Prefix><Blobs><Blob><Name>{name}</Name></Blob>"
                    f"</Blobs><NextMarker>{marker}</NextMarker></EnumerationResults>".encode(), None)
        pages = [page(prefix + "100-ci-10-1.json", "n+/"), page(prefix + "900-ci-10-2.json")]
        with patch.object(scope, "request", side_effect=pages) as request:
            self.assertEqual([(100, "ci-10-1"), (900, "ci-10-2")], list(scope.reuse_guards()))
            self.assertIn("marker=n%2B%2F", request.call_args.args[1])
            self.assertIn("prefix=route66%2F", request.call_args.args[1])
        for name in (prefix + "junk", "elsewhere/100-ci-10-1.json"):
            with patch.object(scope, "request", return_value=page(name)), self.assertRaises(ValueError):
                list(scope.reuse_guards())

    def test_cleanup_rerun_uses_original_state_and_preserves_empty_history(self):
        self.deployment.create(".")
        self.assertEqual(self.scope.data[deploy.ACTIVE]["phase"], "ready")
        self.tf.apply.side_effect = lambda: self.scope.persist()
        with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"):
            deploy.Deployment(self.scope).recover("cleanup", ".")
        self.assertFalse(self.scope.found)
        self.assertEqual(self.scope.data["records/ci-55-1.json"]["phase"], "clean")
        self.assertNotIn("ci-55-2.tfstate", self.scope.data)
        self.assertIn(STATE, self.scope.data)
        deploy.Deployment(self.scope).recover("cleanup", ".")
        self.assertEqual(self.tf.apply.call_count, 2)

    def test_baseline_and_azure_checks_precede_data_tokens(self):
        self.access.before_apply.side_effect = lambda _: self.tf.apply.assert_not_called()
        self.verify.side_effect = lambda _: self.access.authorize.assert_not_called()
        bundle = self.deployment.create(".")
        record = self.deployment.record
        self.access.prepare_settings.assert_called_once_with(self.scope, TARGET)
        self.access.before_apply.assert_called_once_with(record)
        self.verify.assert_called_once_with(record)
        self.access.authorize.assert_called_once_with(record, endpoints(record["resources"]))
        self.aci.run.assert_not_called()
        deploy.Deployment(self.scope).run_aci(bundle)
        self.aci.run.assert_called_once_with(self.scope, record, self.aci.build_bundle.return_value)

    def test_failed_aci_retains_the_parallel_grant_guard_through_cleanup(self):
        self.aci.run.side_effect = TimeoutError("ACI timed out")
        bundle = self.deployment.create(".")
        with self.assertRaises(TimeoutError):
            self.deployment.run_aci(bundle)
        self.access.authorize.assert_called_once()
        self.assertTrue(self.deployment.record["reuse_after"])
        self.tf.apply.side_effect = lambda: self.scope.persist()
        self.deployment.recover("cleanup", ".")
        self.assertEqual(self.deployment.record["phase"], "clean")
        self.deployment.verify_guard(self.deployment.record)

    def test_aci_requires_the_original_attempt_and_intact_bundle(self):
        with tempfile.TemporaryDirectory() as root, patch.dict(os.environ, RUNNER_TEMP=root,
                GITHUB_OUTPUT=str(Path(root) / "output")):
            source = Path(root) / "suite"
            source.write_bytes(b"test")
            deploy.stage_bundle(source)
            digest = Path(os.environ["GITHUB_OUTPUT"]).read_text().strip().split("=")[1]
            with patch.dict(os.environ, ACI_DIGEST=digest):
                deploy.checked_bundle().write_bytes(b"changed")
                with self.assertRaises(ValueError):
                    deploy.checked_bundle()
        bundle = self.deployment.create(".")
        with patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"), self.assertRaises(ValueError):
            self.deployment.run_aci(bundle)
        self.aci.run.assert_not_called()

    def test_cutover_preserves_only_clean_sql_history_and_rejects_foreign_targets(self):
        record = deploy.new_record(self.scope)
        ids = record["resources"]
        server = ids.pop("aci").replace("Microsoft.ContainerInstance/containerGroups/route66-aci-",
                                        "Microsoft.Sql/servers/route66-sql-")
        ids.update(sql_server=server, sql_database=server + "/databases/route66_tests",
                   setup_firewall=server + "/firewallRules/route66-setup",
                   test_firewall=server + "/firewallRules/route66-test")
        record.update(naming=1, phase="clean")
        deploy.validate_record(self.scope, record, TARGET)
        with self.assertRaises(ValueError):
            deploy.validate_record(self.scope, record | {"phase": "reserved"}, TARGET)
        with self.assertRaises(ValueError):
            deploy.validate_record(self.scope, record | {"resources": ids | {"sql_server": "other"}}, TARGET)

    def test_unverified_service_authentication_prevents_authorization(self):
        self.verify.side_effect = ValueError("Unexpected service authentication")
        with self.assertRaises(ValueError):
            self.deployment.create(".")
        self.assertEqual("applying", self.scope.data[deploy.ACTIVE]["phase"])
        self.access.authorize.assert_not_called()

    def test_recovery_requires_verified_baseline_even_with_an_empty_group(self):
        self.deployment.reserve()
        self.access.verify_clean.side_effect = ValueError("Unexpected baseline")
        with self.assertRaisesRegex(ValueError, "Unexpected baseline"):
            self.deployment.recover("cleanup", ".")
        self.assertEqual("destroying", self.scope.data[deploy.ACTIVE]["phase"])
        self.tf.apply.assert_not_called()
        self.assertNotIn("records/" + TARGET + ".json", self.scope.data)

    def test_never_adopt_a_reservation_collision(self):
        self.deployment.reserve()
        self.scope.found.add("namespace")
        for _ in range(2):
            with self.assertRaisesRegex(ValueError, "Unexpected resources before apply"):
                deploy.Deployment(self.scope).recover("cleanup", ".")
        self.access.verify_clean.assert_not_called()
        self.tf.run.assert_not_called()
        self.tf.apply.assert_not_called()

    def test_recovery_check_requires_manual_main_without_destroy_inputs(self):
        with patch.dict(os.environ, ORIGINAL_DEPLOYMENT="", CONFIRMATION=""), patch.object(deploy, "Scope") as scope, \
                patch.object(deploy, "Deployment") as deployment:
            for change in (dict(GITHUB_EVENT_NAME="schedule"), dict(GITHUB_REF="refs/heads/other"),
                           dict(GITHUB_EVENT_NAME="push", GITHUB_REF="refs/tags/v1.0.0"),
                           dict(ORIGINAL_DEPLOYMENT=TARGET), dict(CONFIRMATION="DESTROY")):
                with self.subTest(change=change), patch.dict(os.environ, change), self.assertRaises(ValueError):
                    deploy.main("check")
            scope.assert_not_called()
            deploy.main("check")
            scope.return_value.verify.assert_called_once_with()
            deployment.assert_called_once_with(scope.return_value)
            self.assertEqual([call.check_recovery()], deployment.return_value.method_calls)
            self.access.check_exchanges.assert_not_called()
            with patch.dict(os.environ, CHECK_EXCHANGES="true"):
                deployment.return_value.check_recovery.side_effect = ValueError("open deployment")
                with self.assertRaises(ValueError):
                    deploy.main("check")
                self.access.check_exchanges.assert_not_called()
                deployment.return_value.check_recovery.side_effect = None
                deploy.main("check")
                self.access.check_exchanges.assert_called_once_with(scope.return_value)

    def test_recovery_check_requires_empty_group_and_no_guards_without_a_record(self):
        with patch.object(self.scope, "management", return_value={"value": []}) as resources, \
                patch.object(self.scope, "write") as write:
            self.deployment.check_recovery()
            self.access.verify_clean.assert_called_once_with(None)
            for response in ({"value": [{"id": "unknown"}]}, {"value": [], "nextLink": "more"}):
                resources.return_value = response
                with self.assertRaises(ValueError):
                    self.deployment.check_recovery()
            resources.return_value = {"value": []}
            with patch.object(self.scope, "reuse_guards", return_value=[(1, TARGET)]), self.assertRaises(ValueError):
                self.deployment.check_recovery()
            write.assert_not_called()
        deploy.Terraform.assert_not_called()

    def test_recovery_check_revalidates_clean_history_without_writes(self):
        self.deployment.reserve()
        self.deployment.finish()
        self.access.reset_mock()
        with patch.object(self.scope, "write") as write:
            self.deployment.check_recovery()
            self.access.verify_clean.assert_called_once_with(self.deployment.record)
            self.scope.found.add("namespace")
            with self.assertRaises(ValueError):
                self.deployment.check_recovery()
            write.assert_not_called()
        deploy.Terraform.assert_not_called()

    def test_recovery_check_reports_latest_guard_without_issuing_or_changing_access(self):
        self.deployment.reserve()
        self.deployment.finish()
        deadline = deploy.utc() + 600
        with patch.object(self.scope, "write") as write, patch("builtins.print") as log, \
                patch.object(self.scope, "reuse_guards", return_value=[(deadline, TARGET), (1, TARGET)]):
            self.deployment.check_recovery()
            log.assert_called_once_with("Prior tokens may remain valid until " + deploy.timestamp(deadline), flush=True)
            write.assert_not_called()
            self.access.authorize.assert_not_called()

    def test_recovery_check_never_recovers_an_active_or_expired_record(self):
        record = deploy.new_record(self.scope)
        expires = record["expires"]
        with patch.object(self.scope, "write") as write, patch.object(deploy, "github") as github:
            for phase in ("reserved", "applying", "ready", "destroying"):
                self.deployment.record = dict(record, phase=phase, apply_started=phase != "reserved",
                                              reuse_after=record["created"] + deploy.GUARD_DURATION if phase == "ready" else 0)
                for now in (expires - 1, expires + 1):
                    with self.subTest(phase=phase, now=now), patch.object(deploy, "utc", return_value=now), \
                            self.assertRaises(ValueError):
                        self.deployment.check_recovery()
            write.assert_not_called()
            github.assert_not_called()
        deploy.Terraform.assert_not_called()

    def test_sweeper_checks_independent_record_when_no_azure_record_or_group_resources_remain(self):
        with patch.object(self.scope, "management", return_value={"value": []}):
            self.deployment.recover("sweep", ".")
        self.access.verify_clean.assert_called_once_with(None)

    def test_sweeper_also_checks_independent_active_record_after_prior_clean_operation(self):
        self.deployment.reserve()
        self.deployment.finish()
        self.access.verify_clean.reset_mock()
        self.deployment.recover("sweep", ".")
        self.access.verify_clean.assert_called_once_with(self.deployment.record)

    def test_wrong_attempt_cannot_create_again_or_clean_another_run(self):
        self.deployment.reserve()
        with patch.dict(os.environ, GITHUB_RUN_ID="56"), self.assertRaises(ValueError):
            self.deployment.recover("cleanup", ".")
        with patch.object(deploy, "Scope") as scope, patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"):
            scope.return_value.read.return_value = None, None
            with self.assertRaisesRegex(ValueError, "Restart"):
                deploy.main("provision")
        self.tf.apply.assert_not_called()

    def test_missing_backend_cannot_confirm_cleanup_and_unrecorded_resources_trigger_an_alert(self):
        with self.assertRaisesRegex(ValueError, "Missing original"):
            self.deployment.recover("cleanup", ".")
        with patch.object(self.scope, "management", return_value={"value": [{"id": "unknown"}]}):
            with self.assertRaisesRegex(ValueError, "Unrecorded"):
                self.deployment.recover("sweep", ".")
        self.tf.apply.assert_not_called()

    def test_prior_clean_record_does_not_prove_a_different_attempt_was_destroyed(self):
        self.deployment.reserve()
        self.deployment.finish()
        with patch.dict(os.environ, ORIGINAL_DEPLOYMENT="ci-55-2"), self.assertRaisesRegex(ValueError, "Missing original"):
            self.deployment.recover("cleanup", ".")
        self.tf.apply.assert_not_called()

    def test_late_resources_after_cleanup_block_success_and_further_spending(self):
        self.deployment.reserve()
        self.deployment.finish()
        for source in ("azure", "state"):
            if source == "azure":
                self.scope.found.add("namespace")
            else:
                self.scope.persist("storage")
                self.scope.found.clear()
            for operation in ("cleanup", "destroy", "sweep"):
                with self.subTest(source=source, operation=operation), self.assertRaisesRegex(ValueError, "outstanding"):
                    deploy.Deployment(self.scope).recover(operation, ".")
            with patch.dict(os.environ, GITHUB_RUN_ID="56"), self.assertRaisesRegex(ValueError, "outstanding"):
                deploy.Deployment(self.scope).reserve()
        self.tf.apply.assert_not_called()

    def test_historical_cleanup_does_not_touch_another_active_deployment(self):
        self.deployment.reserve()
        self.deployment.finish()
        with patch.dict(os.environ, GITHUB_RUN_ID="56"):
            deploy.Deployment(self.scope).reserve()
        with self.assertRaisesRegex(ValueError, "Another deployment"):
            deploy.Deployment(self.scope).recover("destroy", ".")
        self.assertEqual(self.scope.data[deploy.ACTIVE]["deployment"], "ci-56-1")
        self.tf.apply.assert_not_called()

    def test_partial_creation_imports_exact_owned_resources_then_retries_transient_failure(self):
        self.deployment.reserve()
        self.deployment.save("applying")
        self.scope.found.add("storage")
        self.tf.run.side_effect = lambda *args: self.scope.persist("storage")
        self.tf.plan.return_value = {"storage"}
        attempts = iter([True, False])

        def remove():
            if next(attempts):
                raise subprocess.CalledProcessError(1, "terraform")
            self.scope.persist()

        self.tf.apply.side_effect = remove
        deploy.Deployment(self.scope).recover("cleanup", ".")
        self.tf.run.assert_called_once_with("import", "-input=false", "-lock-timeout=90s",
                                            ADDRESSES["storage"], self.scope.targets(TARGET)["storage"] + "?api-version=2023-05-01")
        self.assertEqual(self.tf.plan.call_count, 2)
        self.assertEqual(self.scope.data[deploy.ACTIVE]["phase"], "clean")

    def test_delayed_namespace_removal_does_not_repeat_destroy(self):
        self.deployment.create(".")
        self.tf.apply.reset_mock()
        self.tf.apply.side_effect = lambda: self.scope.persist()
        with patch.object(self.scope, "listed_ids", side_effect=[{"namespace"}, {"namespace"}, set()]):
            self.deployment.recover("cleanup", ".")
        self.tf.apply.assert_called_once()
        self.assertEqual("clean", self.scope.data[deploy.ACTIVE]["phase"])

    def test_unconfirmed_deletion_never_reimports_or_records_success(self):
        self.deployment.create(".")
        self.tf.apply.reset_mock()
        self.tf.apply.side_effect = lambda: self.scope.persist()
        with patch.object(self.scope, "listed_ids", return_value={"namespace"}), \
                self.assertRaisesRegex(ValueError, "absence was not confirmed"):
            self.deployment.recover("cleanup", ".")
        self.tf.apply.assert_called_once()
        self.tf.run.assert_not_called()
        self.assertEqual("destroying", self.scope.data[deploy.ACTIVE]["phase"])

    def test_partial_aci_cleanup_precedes_storage_deletion(self):
        self.deployment.reserve()
        self.deployment.save("applying")
        self.scope.persist(*ADDRESSES)
        self.scope.found.add("aci")
        self.aci.remove.side_effect = lambda *_: self.scope.found.remove("aci")
        self.tf.apply.side_effect = lambda: self.scope.persist()
        self.deployment.recover("cleanup", ".")
        self.aci.remove.assert_called_once()
        self.access.verify_clean.assert_called()

    def test_scope_drift_lineage_and_legacy_state_fail_closed(self):
        self.deployment.create(".")
        original = copy.deepcopy(self.scope.data)
        for mutate in (lambda: self.scope.data[deploy.ACTIVE].update(fingerprint="unknown"),
                       lambda: self.scope.data[STATE].update(lineage="other"),
                       lambda: self.scope.data[STATE]["resources"][0].update(type="azurerm_resource_group"),
                       lambda: self.scope.data[STATE]["resources"][0]["instances"][0]["attributes"].update(id="other"),
                       lambda: self.scope.data.pop(STATE)):
            self.scope.data = copy.deepcopy(original)
            mutate()
            with self.assertRaises(ValueError):
                deploy.Deployment(self.scope).recover("cleanup", ".")
        self.assertEqual(self.tf.apply.call_count, 1)

    def test_recovery_rejects_a_copied_record_after_a_group_or_backend_change(self):
        self.deployment.reserve()
        for name in ("AZURE_TEST_RESOURCE_GROUP", "TERRAFORM_STATE_CONTAINER_NAME", "TERRAFORM_STATE_STORAGE_ACCOUNT_NAME",
                     "TERRAFORM_STATE_RESOURCE_GROUP_NAME"):
            with self.subTest(setting=name), patch.dict(os.environ, {name: "different"}):
                with self.assertRaisesRegex(ValueError, "approved scope"):
                    deploy.Deployment(self.scope.reopen())
        self.tf.apply.assert_not_called()

    def test_unconfirmed_deletion_blocks_new_work(self):
        self.deployment.create(".")
        with self.assertRaises(ValueError):
            deploy.Deployment(self.scope).recover("cleanup", ".")
        self.assertEqual(self.scope.data[deploy.ACTIVE]["phase"], "destroying")
        with self.assertRaises(ValueError):
            deploy.Deployment(self.scope).reserve()

    def test_sweeper_never_interferes_with_a_live_run_or_an_unknown_revision(self):
        self.deployment.reserve()
        run = dict(id=55, repository=dict(id=889549186), status="completed", head_sha=SHA)
        with patch.object(deploy, "github") as api:
            self.deployment.recover("sweep", ".")
            api.assert_not_called()
            with patch.object(deploy, "utc", return_value=self.deployment.record["expires"]):
                for override in (dict(status="in_progress"), dict(head_sha="a" * 40), dict(id=56)):
                    api.return_value = run | override
                    with self.assertRaises(ValueError):
                        self.deployment.recover("sweep", ".")
                api.return_value = run
                self.deployment.recover("sweep", ".")
                self.assertEqual(self.deployment.record["phase"], "clean")

    def test_arm_checks_tags_and_cross_checks_list_after_delete(self):
        scope = azure_scope.Scope()
        record = deploy.new_record(scope)
        expected = tags(TARGET, SHA, deploy.timestamp(record["created"]), deploy.timestamp(record["expires"]))
        namespace = dict(id=record["resources"]["namespace"], tags=expected, location="West Europe")
        listed = dict(value=[namespace])
        namespace["tags"] = expected | {"owner": "policy"}
        with patch.object(scope, "management", side_effect=[listed, namespace, None, None]):
            self.assertEqual(scope.inventory(record), {"namespace"})
        with patch.object(scope, "management", side_effect=[listed, namespace | dict(tags=expected | {"run": "other"})]):
            with self.assertRaises(ValueError):
                scope.inventory(record)
        with patch.object(scope, "management", side_effect=[listed, namespace | dict(tags={})]):
            with self.assertRaises(ValueError):
                scope.inventory(record)
        with patch.object(scope, "management", side_effect=[listed, None, None, None, dict(value=[]), None, None, None]):
            self.assertFalse(scope.inventory(record))
        with patch.object(scope, "management", return_value=dict(value=[dict(id="unknown")])):
            with self.assertRaises(ValueError):
                scope.inventory(record)

    def test_blobs_are_conditional_and_locked_or_ambiguous_responses_stop_cleanup(self):
        scope = azure_scope.Scope()
        with patch.object(scope, "request", return_value=(None, "e1")) as request:
            scope.write(deploy.ACTIVE, {})
            self.assertEqual(request.call_args.args[3]["If-None-Match"], "*")
            scope.write(deploy.ACTIVE, {}, "e1")
            self.assertEqual(request.call_args.args[3]["If-Match"], "e1")
        scope.tokens[scope.host] = (azure_scope.utc() + 1000, "synthetic")
        with patch.object(azure_scope.http.client, "HTTPSConnection") as connection:
            response = connection.return_value.getresponse.return_value
            response.read.return_value = json.dumps({}).encode()
            response.status = 200
            response.getheader.return_value = "locked"
            with self.assertRaises(ValueError):
                scope.read(STATE)
            response.status = 404
            response.getheader.return_value = "ContainerNotFound"
            with self.assertRaises(ValueError):
                scope.read(STATE)
            response.getheader.return_value = "BlobNotFound"
            self.assertEqual(scope.read(STATE), (None, None))
            response.status = 429
            with self.assertRaises(OSError):
                scope.read(STATE)
            self.assertEqual(connection.call_count, 6)


if __name__ == "__main__":
    unittest.main()
