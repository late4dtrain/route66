"""No GitHub, Docker or network access during these checks."""

import io
import json
import re
import subprocess
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

import azure_readiness as audit

PRIVATE = "must-not-reach-output"


class ReadinessTests(unittest.TestCase):
    def setUp(self):
        self.repo = dict(full_name=audit.REPOSITORY, private=True, visibility="private", default_branch="main",
                         archived=False, fork=False)
        self.variables = {
            "BOOTSTRAP_ACCOUNT": "bootstrap", "BOOTSTRAP_CONTAINER": "public",
            "PLAN_SQL_ADMIN_ID": "11111111-1111-1111-1111-111111111111", "PLAN_SQL_ADMIN_LOGIN": PRIVATE,
            "AZURE_SETUP_RUNNER": "setup-group", "AZURE_TEST_RUNNER": "test-group",
            "SQL_SETUP_IPV4": "1.1.1.1", "SQL_TEST_IPV4": "8.8.8.8", **dict.fromkeys(audit.SWITCHES, "true"),
        }
        self.names = [*audit.SECRETS, PRIVATE]
        self.template = {"use_immutable_subject": True, "use_default": True}
        self.branch = dict(protected=True)
        self.classic = dict(required_status_checks=dict(strict=True, contexts=list(audit.CHECKS)),
                            required_pull_request_reviews=dict(required_approving_review_count=1,
                                                               dismiss_stale_reviews=True),
                            enforce_admins=dict(enabled=True), allow_force_pushes=dict(enabled=False),
                            allow_deletions=dict(enabled=False))
        self.rules = []
        fake = patch.object(audit.subprocess, "run", side_effect=self.response)
        self.command = fake.start()
        self.addCleanup(fake.stop)

    def response(self, args, **kwargs):
        self.assertEqual(args[:6], ["gh", "api", "--hostname", "github.com", "--method", "GET"])
        self.assertTrue(kwargs["capture_output"])
        self.assertTrue(kwargs["check"])
        self.assertTrue(args[8].startswith("repos/late4dtrain/route66"))
        path = args[8].removeprefix("repos/late4dtrain/route66")
        if path.startswith(("/actions/variables?", "/actions/secrets?")):
            self.assertEqual(args[-2:], ["--paginate", "--slurp"])
            kind = path.split("?")[0].split("/")[-1]
            items = ([dict(name="ROUTE66_" + k, value=v) for k, v in self.variables.items()] if kind == "variables"
                     else [dict(name=name) for name in self.names])
            data = [{"total_count": len(items), kind: rows} for rows in (items[:2], items[2:])]
        else:
            data = {"": self.repo, "/actions/oidc/customization/sub": self.template,
                    "/branches/main": self.branch, "/branches/main/protection": self.classic,
                    "/rules/branches/main": self.rules}[path]
        return subprocess.CompletedProcess(args, 0, json.dumps(data).encode(), PRIVATE.encode())

    def run_audit(self, *args, expected=1):
        output = io.StringIO()
        with redirect_stdout(output):
            self.assertEqual(audit.main(list(args)), expected)
        self.assertNotIn(PRIVATE, output.getvalue())
        self.assertNotIn("8.8.8.8", output.getvalue())
        return output.getvalue()

    def test_metadata_only_get_requests_and_paginated_inventory(self):
        self.run_audit(expected=0)
        self.assertEqual(self.command.call_count, 6)

    def test_inventory_covers_live_workflow_settings_and_excludes_publishing_secrets(self):
        workflows = Path(__file__).resolve().parents[1] / ".github" / "workflows"
        live = "\n".join(path.read_text(encoding="utf-8") for path in workflows.glob("*.yml")
                         if "azure" in path.name or path.name in ("integration-tests.yml", "release.yml"))
        self.assertEqual(set(re.findall(r"secrets\.([A-Z0-9_]+)", live)) - {"NUGET_USER"}, set(audit.SECRETS))
        self.assertEqual(set(re.findall(r"vars\.ROUTE66_([A-Z0-9_]+)", live)),
                         set(self.variables) | {"AZURE_LOCATION"})

    def test_activation_switches_remain_separate_prerequisites(self):
        self.assertEqual(set(audit.SWITCHES),
                         {"AZURE_RECOVERY_ENABLED", "CI_SQL_SERVER", "AZURE_ENABLED", "RELEASE_SQL_SERVER"})
        for switch in audit.SWITCHES:
            with self.subTest(switch=switch):
                self.variables[switch] = "false"
                self.assertIn("ROUTE66_" + switch, self.run_audit())
                self.variables[switch] = "true"

    def test_reports_missing_names_and_unsafe_activation_without_values(self):
        self.names.remove("AZURE_CLIENT_ID")
        self.variables.pop("AZURE_RECOVERY_ENABLED")
        self.variables.update(SQL_TEST_IPV4="10.0.0.2", AZURE_SETUP_RUNNER="ubuntu-24.04",
                              PLAN_SQL_ADMIN_ID="invalid")
        text = self.run_audit()
        for name in ("AZURE_CLIENT_ID", "AZURE_SETUP_RUNNER", "SQL_TEST_IPV4",
                     "AZURE_RECOVERY_ENABLED", "PLAN_SQL_ADMIN_ID", "without recovery"):
            self.assertIn(name, text)

    def test_default_template_is_not_immutable_evidence(self):
        self.template.pop("use_immutable_subject")
        self.assertIn("unconfirmed", self.run_audit())
        self.template.update(use_immutable_subject=True, use_default=False, include_claim_keys=["repo"])
        self.assertIn("template", self.run_audit())

    def test_missing_required_context_or_unprotected_main_blocks(self):
        self.assertEqual(audit.CHECKS, {"PR and main checks", "validate"})
        for context in audit.CHECKS:
            with self.subTest(context=context):
                self.classic["required_status_checks"]["contexts"] = list(audit.CHECKS - {context})
                self.assertIn("strict", self.run_audit())
        self.branch.update(protected=False)
        self.repo.update(private=False)
        text = self.run_audit()
        self.assertIn("Protect main", text)
        self.assertIn("private Route66", text)

    def test_individual_job_names_cannot_replace_the_component_aggregate(self):
        self.classic["required_status_checks"]["contexts"] = [
            "validate", "test", "fork-components", "Containers (full)", "Containers (azure-sql)"]
        self.assertIn("PR and main checks", self.run_audit())

    def test_classic_requires_current_review_and_strict_checks_for_admins(self):
        reviews = self.classic["required_pull_request_reviews"]
        reviews["dismiss_stale_reviews"] = False
        self.assertIn("current approvals", self.run_audit())
        reviews["require_last_push_approval"] = True
        self.run_audit(expected=0)
        reviews["required_approving_review_count"] = 0
        self.assertIn("current approvals", self.run_audit())
        reviews["required_approving_review_count"] = 1
        self.classic["required_status_checks"]["strict"] = False
        self.assertIn("strict", self.run_audit())
        self.classic["required_status_checks"]["strict"] = True
        self.classic["enforce_admins"]["enabled"] = False
        self.assertIn("strict", self.run_audit())

    def test_setup_and_test_labels_cannot_point_to_the_same_runner_pool(self):
        self.variables["AZURE_TEST_RUNNER"] = self.variables["AZURE_SETUP_RUNNER"].upper()
        self.assertIn("separate setup and test runner labels", self.run_audit())

    def test_ruleset_can_supply_protection_when_classic_unavailable(self):
        self.classic.clear()
        self.rules = [dict(type="non_fast_forward"), dict(type="deletion"),
                      dict(type="pull_request", parameters=dict(required_approving_review_count=1,
                                                                dismiss_stale_reviews_on_push=True)),
                      dict(type="required_status_checks", parameters=dict(strict_required_status_checks_policy=True,
                           required_status_checks=[dict(context=context) for context in audit.CHECKS]))]
        self.run_audit(expected=0)
        self.rules[2]["parameters"]["dismiss_stale_reviews_on_push"] = False
        self.assertIn("current approvals", self.run_audit())
        self.rules[2]["parameters"]["require_last_push_approval"] = True
        self.run_audit(expected=0)
        self.rules[3]["parameters"]["required_status_checks"].pop()
        self.assertIn("strict", self.run_audit())

    def test_cli_errors_and_partial_responses_never_leak(self):
        self.command.side_effect = subprocess.CalledProcessError(1, PRIVATE, stderr=PRIVATE)
        self.assertEqual(self.run_audit().count("Unavailable"), 5)
        self.command.side_effect = None
        self.command.return_value = subprocess.CompletedProcess([], 0, b'[{"total_count":1,"secrets":[]}]')
        self.assertIn("Unavailable", self.run_audit())

    @patch.object(audit, "check_egress")
    def test_setup_runner_checks_only_approved_ip(self, check):
        self.run_audit("--runner", "setup", expected=0)
        check.assert_called_once_with("AZURE_SQL_SETUP_IPV4")
        check.side_effect = ValueError(PRIVATE)
        self.run_audit("--runner", "setup")
        check.side_effect = audit.http.client.BadStatusLine(PRIVATE)
        self.run_audit("--runner", "setup")
        self.command.assert_not_called()

    @patch.object(audit, "check_egress")
    def test_test_runner_checks_local_linux_x64_docker_without_writes(self, check):
        def docker(args, **kwargs):
            self.assertEqual(args[0], "docker")
            self.assertNotIn("GH_TOKEN", kwargs["env"])
            key = args[-1]
            value = {"show": "desktop-linux", "{{.Endpoints.docker.Host}}": self.endpoint,
                     "{{.Server.Version}}": "28", "{{.NCPU}}": "4", "{{.MemTotal}}": "8589934592",
                     "{{json .}}": json.dumps(self.info)}[key]
            return subprocess.CompletedProcess(args, 0, value.encode())

        self.command.side_effect = docker
        self.info = dict(OSType="linux", Architecture="x86_64", Plugins=dict(Network=["bridge"]),
                         SecurityOptions=["name=seccomp,profile=builtin"])
        self.endpoint = "unix:///var/run/docker.sock"
        self.run_audit("--runner", "test", expected=0)
        check.assert_called_once_with("AZURE_SQL_TEST_IPV4")
        self.info.update(Architecture="arm64")
        self.assertIn("x64 Docker", self.run_audit("--runner", "test"))
        self.endpoint = "tcp://example.invalid"
        self.command.reset_mock()
        self.run_audit("--runner", "test")
        self.assertEqual(self.command.call_count, 2)
