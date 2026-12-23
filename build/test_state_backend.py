import json
import os
import signal
import subprocess
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import Mock, patch

import state_backend as backend


SUB = "abcd1234-1111-2222-3333-444444444444"
RUN = "ci-567-1"
KEY = f"route66/{SUB}/{RUN}.tfstate"
ENV = dict(GITHUB_REPOSITORY="late4dtrain/route66", GITHUB_REPOSITORY_ID="889549186",
           GITHUB_REPOSITORY_OWNER_ID="52351969", GITHUB_REF="refs/heads/main", GITHUB_REF_PROTECTED="true",
           GITHUB_EVENT_NAME="workflow_dispatch", RUNNER_ENVIRONMENT="github-hosted", GITHUB_RUN_ID="567",
           GITHUB_RUN_ATTEMPT="1", ARM_SUBSCRIPTION_ID=SUB, ARM_CLIENT_ID=SUB, ARM_TENANT_ID=SUB,
           ACTIONS_ID_TOKEN_REQUEST_URL="synthetic", ACTIONS_ID_TOKEN_REQUEST_TOKEN="synthetic", PATH="test",
           TERRAFORM_STATE_RESOURCE_GROUP_NAME="state", TERRAFORM_STATE_STORAGE_ACCOUNT_NAME="account",
           TERRAFORM_STATE_CONTAINER_NAME="container")


def plan(create):
    change = dict(actions=["create" if create else "delete"], before=None if create else RUN,
                  after=RUN if create else None)
    return dict(applyable=True, complete=True, errored=False, planned_values=dict(root_module={}),
                output_changes=dict(drill=change))


def state(marker=True, **changes):
    return json.dumps(dict(outputs={"drill": dict(type="string", value=RUN)} if marker else {},
                           version=4, lineage=SUB, resources=[], serial=1 if marker else 2) | changes)


class BackendTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, ENV, clear=True))
        self.invoke = self.enterContext(patch.object(backend, "terraform_command"))

    def test_rejects_wrong_run_scope_or_identity_before_initialization(self):
        for change in (dict(GITHUB_RUN_ATTEMPT="2"), dict(GITHUB_RUN_ID="568"), dict(GITHUB_REF_PROTECTED="false"),
                       dict(GITHUB_REPOSITORY_ID="42"), dict(GITHUB_EVENT_NAME="push"), dict(ARM_USE_CLI="true"),
                       dict(ARM_USE_OIDC="false"), dict(ARM_USE_AZUREAD="false"), dict(ARM_SUBSCRIPTION_ID=SUB[::-1])):
            with self.subTest(change=change), patch.dict(os.environ, change), self.assertRaises(ValueError):
                backend.run_backend(SUB, RUN)
        self.invoke.assert_not_called()

    def test_rejects_incompatible_terraform_and_unexpected_workspaces(self):
        for version, workspaces in (("1.9.0", b"* default"), (backend.VERSION, b"* default\n  other")):
            with self.subTest(version=version), self.assertRaises(ValueError):
                self.invoke.side_effect = [json.dumps(dict(terraform_version=version)), b"", workspaces]
                backend.run_backend(SUB, RUN)

    def test_only_the_approved_output_may_be_applied(self):
        for change in (dict(resource_changes=[{}]), dict(resource_drift=[{}]), dict(complete=False),
                       dict(output_changes={}), dict(output_changes=plan(False)["output_changes"]),
                       dict(planned_values=dict(root_module=dict(resources=[{}])))):
            tf = Mock(return_value=json.dumps(plan(True) | change))
            with self.subTest(change=change), self.assertRaises(ValueError):
                backend._apply_output(tf, None, RUN)
            self.assertEqual(["plan", "show"], [c.args[0] for c in tf.call_args_list])

    def exercise(self, reopened, final):
        with patch.object(backend, "_check_contention") as contend, patch.dict(
                os.environ, TF_WORKSPACE="other", TF_CLI_ARGS_apply="-lock=false", BASH_ENV="untrusted",
                ARM_ACCESS_KEY="forbidden", TF_LOG="trace", GH_TOKEN="unrelated"):
            initialized = [json.dumps(dict(terraform_version=backend.VERSION)), b"", b"* default\n"]
            self.invoke.side_effect = [*initialized, b"", json.dumps(plan(True)), b"", state(),
                                       *initialized, reopened, b"", json.dumps(plan(False)), b"", final]
            backend.run_backend(SUB, RUN)
        init = [c for c in self.invoke.call_args_list if c.args == ("bash", "./init-ci.sh")]
        self.assertEqual(2, len(set(c.kwargs["cwd"] for c in init)))
        for call in init:
            self.assertFalse(call.kwargs["cwd"].exists())
            env = call.kwargs["env"]
            self.assertFalse(set(env) & {"TF_WORKSPACE", "TF_CLI_ARGS_apply", "BASH_ENV", "ARM_ACCESS_KEY",
                                         "TF_LOG", "GH_TOKEN"})
            self.assertEqual(RUN, env["DEPLOYMENT_ID"])
            self.assertEqual(("true", "true", "false"), (env["ARM_USE_OIDC"], env["ARM_USE_AZUREAD"], env["ARM_USE_CLI"]))
        contend.assert_called_once_with(init[1].kwargs["cwd"], init[1].kwargs["env"], KEY)

    def test_reopens_same_remote_state_then_persists_only_empty_state(self):
        self.exercise(state(), state(False))

    def test_rejects_replacement_or_nonempty_final_state(self):
        for restored, final in ((state(lineage=SUB[::-1]), state(False)), (state(serial=9), state(False)),
                                (state(), state(False, resources=[{}])), (state(), state(False, serial=1)),
                                (state(), state()), (state(), state(False, lineage=SUB[::-1]))):
            with self.subTest(restored=restored, final=final), self.assertRaises(ValueError):
                self.exercise(restored, final)

    def contention(self, holder, rival):
        with TemporaryDirectory() as temp, patch.object(subprocess, "Popen") as start, \
                patch.object(Path, "read_bytes", side_effect=[b"Enter a value:", b"Apply cancelled."]):
            start.return_value.__enter__.side_effect = [holder, rival]
            holder.poll.return_value = None
            holder.returncode = 1
            backend._check_contention(Path(temp), ENV, KEY)

    def test_requires_a_matching_competing_lock_failure_and_always_declines_holder(self):
        error = f"Error acquiring the state lock\nPath: container/{KEY}\nOperation: OperationTypeApply\n"
        for code, message in [(1, error), (0, error), (1, "Access denied"), (1, error.replace(KEY, "other")),
                              (1, error.replace("container/", "other/"))]:
            with self.subTest(message=message, code=code):
                holder, rival = Mock(), Mock(returncode=code)
                rival.communicate.return_value = (None, message.encode())
                if code == 1 and message == error:
                    self.contention(holder, rival)
                else:
                    with self.assertRaises(ValueError):
                        self.contention(holder, rival)
                holder.communicate.assert_called_once_with(b"no\n", timeout=30)

    def test_competing_plan_timeout_allows_graceful_unlock_before_kill_and_declines_holder(self):
        for hung in (False, True):
            holder, rival = Mock(), Mock()
            timeout = subprocess.TimeoutExpired("terraform", 40)
            rival.communicate.side_effect = [timeout, timeout if hung else (None, b"")]
            with self.subTest(hung=hung), self.assertRaises(subprocess.TimeoutExpired):
                self.contention(holder, rival)
            rival.send_signal.assert_called_once_with(signal.SIGINT)
            self.assertEqual([40, 30], [c.kwargs["timeout"] for c in rival.communicate.call_args_list])
            self.assertEqual(int(hung), rival.kill.call_count)
            holder.communicate.assert_called_once_with(b"no\n", timeout=30)
