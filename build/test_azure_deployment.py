"""Characterise staging, partial failure and cleanup without a real backend or resource."""

import copy
import json
import os
import signal
import subprocess
import unittest
from unittest.mock import call, patch

import azure_deployment as deploy
import azure_scope
from azure_plan import ADDRESSES, endpoints, tags

GUID = "11111111-1111-1111-1111-111111111111"
SHA = "b" * 40
TARGET = "ci-55-1"
STATE = TARGET + ".tfstate"
SETTINGS = dict(ARM_CLIENT_ID=GUID, ARM_TENANT_ID=GUID, ARM_SUBSCRIPTION_ID=GUID,
                AZURE_SQL_ADMIN_ID="22222222-2222-2222-2222-222222222222", AZURE_SQL_ADMIN_LOGIN="test-admin",
                AZURE_SQL_SETUP_IPV4="8.8.8.8", AZURE_SQL_TEST_IPV4="9.9.9.9",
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

    def read(self, key):
        return copy.deepcopy(self.data.get(key)), self.etags.get(key)

    def write(self, key, record, etag=None):
        if self.etags.get(key) != etag:
            raise ValueError("Conflict")
        self.data[key] = copy.deepcopy(record)
        self.etags[key] = (etag or 0) + 1
        return self.etags[key]

    def inventory(self, record, *, complete=False):
        return self.found.copy()

    def persist(self, *resources):
        ids = self.targets(TARGET)
        items = []
        for key in resources:
            kind, name = ADDRESSES[key].split(".")
            items.append(dict(mode="managed", type=kind, name=name, instances=[dict(attributes=dict(id=ids[key]))]))
        self.write(STATE, dict(version=4, lineage="example", resources=items), self.etags.get(STATE))
        self.found = set(resources)


class TerraformTimeoutTests(unittest.TestCase):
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
        self.scope = Storage()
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
        with patch.dict(os.environ, GITHUB_EVENT_NAME="push", GITHUB_SHA="a" * 40), \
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

    def test_plan_never_applies_or_reuses_an_id(self):
        self.deployment.create("plan", ".")
        self.tf.apply.assert_not_called()
        self.access.prepare_settings.assert_not_called()
        self.access.before_apply.assert_not_called()
        self.access.authorize.assert_not_called()
        self.access.verify_clean.assert_called_once()
        self.assertEqual(self.scope.data[deploy.ACTIVE]["phase"], "clean")
        with self.assertRaises(ValueError):
            self.deployment.reserve()

    def test_cleanup_rerun_uses_original_state_and_preserves_empty_history(self):
        self.deployment.create("apply", ".")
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

    def test_independent_approval_and_azure_checks_precede_data_tokens(self):
        self.access.before_apply.side_effect = lambda _: self.tf.apply.assert_not_called()
        self.verify.side_effect = lambda _: self.access.authorize.assert_not_called()
        self.deployment.create("provision", ".")
        record = self.deployment.record
        self.access.prepare_settings.assert_called_once_with(self.scope, TARGET)
        self.access.before_apply.assert_called_once_with(record)
        self.verify.assert_called_once_with(record)
        self.access.authorize.assert_called_once_with(record, endpoints(record["resources"]))
        with patch.dict(os.environ, AZURE_SQL_TEST_IPV4="10.0.0.1"):
            self.assertEqual("9.9.9.9", deploy.variables(self.scope, record)["sql_test_ipv4"])

    def test_unverified_service_authentication_prevents_authorization(self):
        self.verify.side_effect = ValueError("Unexpected service authentication")
        with self.assertRaises(ValueError):
            self.deployment.create("provision", ".")
        self.assertEqual("applying", self.scope.data[deploy.ACTIVE]["phase"])
        self.access.authorize.assert_not_called()

    def test_recovery_requires_revocation_even_with_an_empty_group(self):
        self.deployment.reserve()
        self.access.revoke.side_effect = ValueError("Independent revocation not confirmed")
        with self.assertRaisesRegex(ValueError, "Independent revocation"):
            self.deployment.recover("cleanup", ".")
        self.assertEqual("destroying", self.scope.data[deploy.ACTIVE]["phase"])
        self.tf.apply.assert_not_called()
        self.access.revoke.side_effect = None
        self.access.verify_clean.side_effect = ValueError("Bootstrap record incomplete")
        with self.assertRaisesRegex(ValueError, "Bootstrap record"):
            self.deployment.recover("cleanup", ".")
        self.assertNotIn("records/" + TARGET + ".json", self.scope.data)

    def test_revoke_even_when_ownership_blocks_cleanup_and_never_adopt_a_reservation_collision(self):
        self.deployment.reserve()
        self.scope.found.add("namespace")
        for _ in range(2):
            with self.assertRaisesRegex(ValueError, "Unexpected resources before apply"):
                deploy.Deployment(self.scope).recover("cleanup", ".")
        self.assertEqual(2, self.access.revoke.call_count)
        self.tf.run.assert_not_called()
        self.tf.apply.assert_not_called()

    def test_sweeper_checks_independent_record_when_no_azure_record_or_group_resources_remain(self):
        with patch.object(self.scope, "management", return_value={"value": []}):
            self.deployment.recover("sweep", ".")
        self.access.verify_clean.assert_called_once_with(None)

    def test_sweeper_also_checks_independent_active_record_after_prior_clean_operation(self):
        self.deployment.create("plan", ".")
        self.access.verify_clean.reset_mock()
        self.deployment.recover("sweep", ".")
        self.assertEqual([call(self.deployment.record), call(None)], self.access.verify_clean.call_args_list)

    def test_wrong_attempt_cannot_create_again_or_clean_another_run(self):
        self.deployment.reserve()
        with patch.dict(os.environ, GITHUB_RUN_ID="56"), self.assertRaises(ValueError):
            self.deployment.recover("cleanup", ".")
        with patch.object(deploy, "Scope") as scope, patch.dict(os.environ, GITHUB_RUN_ATTEMPT="2"):
            scope.return_value.read.return_value = None, None
            with self.assertRaisesRegex(ValueError, "Restart"):
                deploy.main("apply")
        self.tf.apply.assert_not_called()

    def test_missing_backend_cannot_confirm_cleanup_and_unrecorded_resources_trigger_an_alert(self):
        with self.assertRaisesRegex(ValueError, "Missing original"):
            self.deployment.recover("cleanup", ".")
        with patch.object(self.scope, "management", return_value={"value": [{"id": "unknown"}]}):
            with self.assertRaisesRegex(ValueError, "Unrecorded"):
                self.deployment.recover("sweep", ".")
        self.tf.apply.assert_not_called()

    def test_prior_clean_record_does_not_prove_a_different_attempt_was_destroyed(self):
        self.deployment.create("plan", ".")
        with patch.dict(os.environ, ORIGINAL_DEPLOYMENT="ci-55-2"), self.assertRaisesRegex(ValueError, "Missing original"):
            self.deployment.recover("cleanup", ".")
        self.tf.apply.assert_not_called()

    def test_late_resources_after_cleanup_block_success_and_further_spending(self):
        self.deployment.create("plan", ".")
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
        self.deployment.create("plan", ".")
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

    def test_sql_server_import_precedes_owned_children_and_revoke_precedes_removal(self):
        self.deployment.reserve()
        self.deployment.save("applying")
        keys = ["sql_server", "sql_database", "setup_firewall"]
        self.scope.found.update(keys)
        self.tf.plan.return_value = set(keys)
        self.tf.run.side_effect = lambda *args: self.scope.persist(*keys)
        self.tf.apply.side_effect = lambda: self.scope.persist()
        self.access.revoke.side_effect = lambda _: self.tf.run.assert_not_called()
        self.deployment.recover("cleanup", ".")
        self.access.revoke.assert_called_once()
        self.assertEqual(self.tf.run.call_args_list, [
            call("import", "-input=false", "-lock-timeout=90s", ADDRESSES[key], self.scope.targets(TARGET)[key])
            for key in keys])

    def test_scope_drift_lineage_and_legacy_state_fail_closed(self):
        self.deployment.create("apply", ".")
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

    def test_recovery_rejects_a_copied_record_after_a_backend_change(self):
        self.deployment.reserve()
        for name in ("TERRAFORM_STATE_CONTAINER_NAME", "TERRAFORM_STATE_STORAGE_ACCOUNT_NAME",
                     "TERRAFORM_STATE_RESOURCE_GROUP_NAME"):
            with self.subTest(setting=name), patch.dict(os.environ, {name: "different"}):
                changed = Storage()
                changed.data, changed.etags = self.scope.data, self.scope.etags
                with self.assertRaisesRegex(ValueError, "approved scope"):
                    deploy.Deployment(changed)
        self.tf.apply.assert_not_called()

    def test_unconfirmed_deletion_blocks_new_work(self):
        self.deployment.create("apply", ".")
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
