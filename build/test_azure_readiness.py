"""No GitHub, Docker or network access during these checks."""

import io
import json
import re
import subprocess
import unittest
from contextlib import redirect_stderr, redirect_stdout
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import patch

import azure_readiness as audit

PRIVATE = "must-not-reach-output"
SOLO = ("--manual-only", "--solo-until", "2027-01-22")


class ReadinessTests(unittest.TestCase):
    def setUp(self):
        self.repo = dict(full_name="late4dtrain/route66", private=False, visibility="public", default_branch="main",
                         archived=False, fork=False, id=889549186, owner=dict(id=52351969))
        self.variables = dict.fromkeys(audit.SWITCHES, "true")
        self.variables["AZURE_LOCATION"] = "uksouth"
        self.environments = {
            name: dict(name=name, can_admins_bypass=False, protection_rules=[dict(type="branch_policy")],
                       deployment_branch_policy=dict(protected_branches=False, custom_branch_policies=True))
            for name in ("azure-release", "nuget")
        }
        self.policies = {name: [dict(name="v*", type="tag")] for name in self.environments}
        self.environment_secrets = {"azure-release": [], "nuget": ["NUGET_USER"]}
        self.hosted = dict(RUNNER_ENVIRONMENT="github-hosted", RUNNER_OS="Linux", RUNNER_ARCH="X64")
        self.names = [*audit.SECRETS, PRIVATE]
        self.template = {"use_immutable_subject": True, "use_default": True}
        self.branch = dict(protected=True)
        self.classic = dict(required_status_checks=dict(strict=True, contexts=list(audit.CHECKS)),
                            required_pull_request_reviews=dict(required_approving_review_count=1,
                                                               dismiss_stale_reviews=True),
                            enforce_admins=dict(enabled=True), allow_force_pushes=dict(enabled=False),
                            allow_deletions=dict(enabled=False))
        self.rules = []
        self.ruleset = {}
        self.shared = {"secrets": [], "variables": []}
        fake = patch.object(audit.subprocess, "run", side_effect=self.response)
        self.command = fake.start()
        self.addCleanup(fake.stop)

    def response(self, args, **kwargs):
        self.assertEqual(args[:6], ["gh", "api", "--hostname", "github.com", "--method", "GET"])
        self.assertTrue(kwargs["capture_output"])
        self.assertTrue(kwargs["check"])
        self.assertTrue(args[8].startswith("repos/late4dtrain/route66"))
        path = args[8].removeprefix("repos/late4dtrain/route66")
        if path.startswith("/environments/"):
            name = path.split("/")[2]
            if path.endswith("/secrets?per_page=100"):
                self.assertEqual(args[-2:], ["--paginate", "--slurp"])
                rows = [dict(name=item) for item in self.environment_secrets[name]]
                data = [dict(total_count=len(rows), secrets=rows)]
            elif path.endswith("/deployment-branch-policies?per_page=100"):
                data = dict(total_count=len(self.policies[name]), branch_policies=self.policies[name])
            else:
                data = self.environments[name]
        elif path.startswith("/actions/organization-"):
            self.assertEqual(args[-2:], ["--paginate", "--slurp"])
            kind = path.split("?")[0].removeprefix("/actions/organization-")
            data = [{"total_count": len(self.shared[kind]), kind: self.shared[kind]}]
        elif path.startswith(("/actions/variables?", "/actions/secrets?")):
            self.assertEqual(args[-2:], ["--paginate", "--slurp"])
            kind = path.split("?")[0].split("/")[-1]
            items = ([dict(name="ROUTE66_" + k, value=v) for k, v in self.variables.items()] if kind == "variables"
                     else [dict(name=name) for name in self.names])
            data = [{"total_count": len(items), kind: rows} for rows in (items[:2], items[2:])]
        else:
            data = {"": self.repo, "/actions/oidc/customization/sub": self.template,
                    "/branches/main": self.branch, "/branches/main/protection": self.classic,
                    "/rules/branches/main": self.rules, "/rulesets/42": self.ruleset}[path]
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
        self.assertEqual(self.command.call_count, 12)

    def prepare_solo(self):
        clock = self.enterContext(patch.object(audit, "datetime"))
        clock.now.return_value = datetime(2026, 12, 23, tzinfo=timezone.utc)
        self.names.remove("AZURE_RELEASE_CLIENT_ID")
        del self.variables["RELEASE_SQL_SERVER"]
        self.classic["required_pull_request_reviews"]["required_approving_review_count"] = 0
        self.classic["required_conversation_resolution"] = {"enabled": True}
        self.rules = [dict(type="update", ruleset_source_type="Repository", ruleset_source=audit.REPOSITORY,
                           ruleset_id=42)]
        self.ruleset = dict(id=42, source_type="Repository", source=audit.REPOSITORY, enforcement="active",
                            target="branch", conditions=dict(ref_name=dict(include=["refs/heads/main"], exclude=[])),
                            rules=[dict(type="update", parameters=dict(update_allows_fetch_and_merge=False))],
                            bypass_actors=[dict(actor_type="RepositoryRole", actor_id=5, bypass_mode="pull_request")])
        return clock

    def test_solo_is_explicit_manual_only_and_expires_at_utc_midnight(self):
        clock = self.prepare_solo()
        for args in (SOLO[1:], ("--runner", "setup", *SOLO[1:]), ("--manual-only", "--solo", SOLO[-1]),
                     *[(*SOLO[:2], end) for end in ("2026-12-22", "2027-01-23", "20270122", "2026-12-32")]):
            with self.subTest(args=args), redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as error:
                audit.main(args)
            self.assertEqual(error.exception.code, 2)
        clock.now.return_value = datetime(2027, 1, 23, tzinfo=timezone.utc)
        with redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            audit.main(SOLO)
        self.command.assert_not_called()
        clock.now.return_value = datetime(2027, 1, 22, 23, 59, 59, tzinfo=timezone.utc)
        self.assertIn("2027-01-22 UTC", self.run_audit(*SOLO, expected=0))
        clock.now.assert_called_with(timezone.utc)
        self.assertIn("current approvals", self.run_audit("--manual-only"))
        self.assertIn("current approvals", self.run_audit())

    def test_solo_requires_classic_pr_rules_even_for_admins(self):
        self.prepare_solo()
        review = self.classic["required_pull_request_reviews"]
        review["bypass_pull_request_allowances"] = dict(users=[], teams=[], apps=[])
        self.run_audit(*SOLO, expected=0)
        for key, value in (("enforce_admins", False), ("allow_force_pushes", True),
                           ("allow_deletions", True), ("required_conversation_resolution", False)):
            with self.subTest(key=key), patch.dict(self.classic[key], enabled=value):
                self.assertIn("classic", self.run_audit(*SOLO))
        for change in (dict(strict=False), dict(contexts=["validate"]), dict(contexts=["PR and main checks"])):
            with self.subTest(change=change), patch.dict(self.classic["required_status_checks"], change):
                self.assertIn("classic", self.run_audit(*SOLO))
        for invalid in (None, {}, [], dict(users=[], teams=[]),
                        *[review["bypass_pull_request_allowances"] | {key: [PRIVATE]}
                          for key in ("users", "teams", "apps")]):
            with self.subTest(invalid=invalid), patch.dict(review, bypass_pull_request_allowances=invalid):
                self.assertIn("[BLOCKED] Branch safeguards", self.run_audit(*SOLO))
        with patch.dict(self.classic, required_pull_request_reviews=None):
            self.assertIn("[BLOCKED] Branch safeguards", self.run_audit(*SOLO))

    def test_solo_cannot_infer_admin_pr_only_bypass_from_public_rules(self):
        self.prepare_solo()
        for change in (dict(ruleset_source_type="Organization"), dict(ruleset_source="other/repo"),
                       dict(type="deletion"), dict(ruleset_id="42")):
            with self.subTest(change=change), patch.dict(self.rules[0], change):
                self.assertIn("[BLOCKED] Branch safeguards", self.run_audit(*SOLO))
        for change in (dict(id=43), dict(target="tag"), dict(source="other/repo"), dict(source_type="Organization"),
                       dict(enforcement="evaluate"), dict(conditions=dict(ref_name=dict(include=["~ALL"], exclude=[]))),
                       dict(rules=[dict(type="update", parameters=dict(update_allows_fetch_and_merge=True))]),
                       dict(rules=[dict(type="update"), dict(type="pull_request")])):
            with self.subTest(change=change), patch.dict(self.ruleset, change):
                self.assertIn("[BLOCKED] Branch safeguards", self.run_audit(*SOLO))
        actor, = self.ruleset.pop("bypass_actors")
        self.assertIn("Unavailable", self.run_audit(*SOLO))
        for actors in ([], [actor, actor], [dict(actor, actor_id=4)], [dict(actor, actor_id=5.0)],
                       [dict(actor, bypass_mode="always")], [dict(actor, actor_type="Team")]):
            with self.subTest(actors=actors), patch.dict(self.ruleset, bypass_actors=actors):
                self.assertIn("[BLOCKED] Branch safeguards", self.run_audit(*SOLO))

    def test_solo_checks_repository_and_inherited_release_settings(self):
        self.prepare_solo()
        self.variables["RELEASE_SQL_SERVER"] = "false"
        self.run_audit(*SOLO, expected=0)
        for name in ("AZURE_RELEASE_CLIENT_ID", "NUGET_USER"):
            with patch.object(self, "names", [*self.names, name]):
                self.assertIn("release credentials", self.run_audit(*SOLO))
            with patch.dict(self.shared, secrets=[dict(name=name)]):
                self.assertIn("release credentials", self.run_audit(*SOLO))
        for value in ("true", "TRUE", PRIVATE):
            with patch.dict(self.variables, RELEASE_SQL_SERVER=value):
                self.assertIn("RELEASE_SQL_SERVER", self.run_audit(*SOLO))
            with patch.dict(self.shared, variables=[dict(name="ROUTE66_RELEASE_SQL_SERVER", value=value)]):
                self.assertIn("RELEASE_SQL_SERVER", self.run_audit(*SOLO))

    def test_manual_only_omits_only_release_requirements(self):
        self.names.remove("AZURE_RELEASE_CLIENT_ID")
        del self.variables["RELEASE_SQL_SERVER"]
        self.assertIn("Manual trial only", self.run_audit("--manual-only", expected=0))
        self.variables["RELEASE_SQL_SERVER"] = "false"
        self.run_audit("--manual-only", expected=0)
        full = self.run_audit()
        self.assertIn("AZURE_RELEASE_CLIENT_ID", full)
        self.assertIn("ROUTE66_RELEASE_SQL_SERVER", full)
        for name in set(audit.SECRETS) - {"AZURE_RELEASE_CLIENT_ID"}:
            with self.subTest(missing=name), patch.object(self, "names", [n for n in self.names if n != name]):
                self.assertIn(name, self.run_audit("--manual-only"))
        for switch in set(audit.SWITCHES) - {"RELEASE_SQL_SERVER"}:
            with self.subTest(disabled=switch), patch.dict(self.variables, {switch: "false"}):
                self.assertIn("ROUTE66_" + switch, self.run_audit("--manual-only"))
        self.classic["required_pull_request_reviews"]["required_approving_review_count"] = 0
        self.template.pop("use_immutable_subject")
        self.repo["fork"] = True
        blocked = self.run_audit("--manual-only")
        for finding in ("current approvals", "unconfirmed", "public Route66"):
            self.assertIn(finding, blocked)

    def test_only_the_public_original_repository_is_eligible(self):
        for change in (dict(private=True), dict(visibility="private"), dict(visibility="internal"),
                       dict(archived=True), dict(fork=True), dict(full_name="another/route66"),
                       dict(default_branch="develop"), dict(id=889549187), dict(owner=dict(id=52351970)),
                       dict(id=889549186.0), dict(owner=dict(id="52351969")), dict(owner=None)):
            with self.subTest(change=change), patch.dict(self.repo, change):
                self.assertIn("public Route66", self.run_audit())
        for field in self.repo.copy():
            with self.subTest(missing=field), patch.dict(self.repo, {}):
                del self.repo[field]
                self.assertIn("public Route66", self.run_audit())

    def test_inventory_covers_live_workflow_settings_and_excludes_publishing_secrets(self):
        workflows = Path(__file__).resolve().parents[1] / ".github" / "workflows"
        live = "\n".join(path.read_text(encoding="utf-8") for path in workflows.glob("*.yml")
                         if "azure" in path.name or path.name in ("integration-tests.yml", "release.yml"))
        self.assertEqual(set(re.findall(r"secrets\.([A-Z0-9_]+)", live)) - {"NUGET_USER"}, set(audit.SECRETS))
        self.assertEqual(set(re.findall(r"vars\.ROUTE66_([A-Z0-9_]+)", live)),
                         set(self.variables))

    def test_live_runs_require_an_explicit_region(self):
        del self.variables["AZURE_LOCATION"]
        for flags in ((), ("--manual-only",)):
            with self.subTest(flags=flags):
                self.assertIn("ROUTE66_AZURE_LOCATION", self.run_audit(*flags))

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
        self.names.remove("ROUTE66_AZURE_IDENTITIES")
        self.variables.update(AZURE_LOCATION=PRIVATE)
        text = self.run_audit()
        for name in ("AZURE_CLIENT_ID", "ROUTE66_AZURE_IDENTITIES", "AZURE_LOCATION",
                     "AZURE_RECOVERY_ENABLED", "without recovery"):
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
        self.assertIn("Protect main", self.run_audit())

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

    def test_only_exact_tag_environment_with_no_bypass_or_pauses(self):
        for name in self.environments:
            for altered in (dict(name="other"), dict(can_admins_bypass=True), dict(can_admins_bypass=None),
                            dict(protection_rules=[dict(type="required_reviewers")]),
                            dict(protection_rules=[dict(type="wait_timer")]),
                            dict(protection_rules=[dict(type="custom")]),
                            dict(deployment_branch_policy=dict(protected_branches=True, custom_branch_policies=True))):
                with self.subTest(name=name, altered=altered), patch.dict(self.environments[name], altered):
                    self.assertIn("without reviewers", self.run_audit())
                    self.run_audit("--manual-only", expected=0)
            for policies in ([], [dict(name="v*", type="branch")], [dict(name="v*")], [dict(name="*", type="tag")],
                             self.policies[name] + [dict(name="main", type="branch")]):
                with self.subTest(name=name, policies=policies), patch.dict(self.policies, {name: policies}):
                    self.assertIn("tag rule", self.run_audit())
            with patch.dict(self.environment_secrets, {name: [PRIVATE]}):
                self.assertIn("NUGET_USER", self.run_audit())
        self.environment_secrets["nuget"] = []
        self.assertIn("NUGET_USER", self.run_audit())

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
        self.assertEqual(self.run_audit().count("Unavailable"), 7)
        self.command.side_effect = None
        self.command.return_value = subprocess.CompletedProcess([], 0, b'[{"total_count":1,"secrets":[]}]')
        self.assertIn("Unavailable", self.run_audit())

    def test_hosted_setup_requires_docker_and_makes_no_repository_queries(self):
        with patch.object(audit, "docker", return_value=[]) as engine:
            with patch.dict(audit.os.environ, self.hosted, clear=True):
                self.run_audit("--runner", "setup", expected=0)
            engine.assert_called_once()
            for change in (dict(RUNNER_ENVIRONMENT="self-hosted"), dict(RUNNER_OS="Windows"), dict(RUNNER_ARCH="ARM64")):
                with self.subTest(change=change), patch.dict(audit.os.environ, self.hosted | change):
                    self.assertIn("GitHub-hosted", self.run_audit("--runner", "setup"))
        self.command.assert_not_called()

    def test_test_runner_checks_local_linux_x64_docker_without_writes(self):
        self.enterContext(patch.dict(audit.os.environ, self.hosted))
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
        self.info.update(Architecture="arm64")
        self.assertIn("x64 Docker", self.run_audit("--runner", "test"))
        self.endpoint = "tcp://example.invalid"
        self.command.reset_mock()
        self.run_audit("--runner", "test")
        self.assertEqual(self.command.call_count, 2)
