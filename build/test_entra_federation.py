import copy
import io
import json
import os
import subprocess
import tempfile
import unittest
import uuid
from pathlib import Path
from unittest.mock import patch

import entra_federation as federation


def guid(n):
    return str(uuid.UUID(int=n))


class FederationTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, TMPDIR=tempfile.gettempdir(), clear=True))
        self.config = dict(owner_id="52351969", repository_id="889549186", trusted_ref="refs/heads/main",
                           tenant_id=guid(1), subscription_id=guid(2),
                           main_client_id=guid(3), main_principal_id=guid(4))
        self.trust = dict(name="route66-main", issuer="https://token.actions.githubusercontent.com",
                          subject="repo:late4dtrain@52351969/route66@889549186:ref:refs/heads/main",
                          audiences=["api://AzureADTokenExchange"])
        app = dict(appId=guid(3), id=guid(5), displayName="route66-github-azure-ci", keyCredentials=[],
                   passwordCredentials=[], signInAudience="AzureADMyOrg", requiredResourceAccess=[],
                   web=dict(redirectUris=[]), spa=dict(redirectUris=[]), publicClient=dict(redirectUris=[]))
        sp = dict(appId=guid(3), id=guid(4), displayName=app["displayName"], accountEnabled=True,
                  appOwnerOrganizationId=guid(1), servicePrincipalType="Application",
                  keyCredentials=[], passwordCredentials=[])
        self.lookups = [dict(id=889549186, owner=dict(id=52351969), full_name="late4dtrain/route66",
                             private=False, visibility="public", default_branch="main", archived=False, fork=False),
                        dict(tenantId=guid(1), id=guid(2), user={"type": "user"}, environmentName="AzureCloud"),
                        app, sp, dict(value=[]), dict(value=[]), dict(value=[]), [], []]

    def test_prepare_uses_no_cli_and_refuses_existing_or_repository_paths(self):
        with (tempfile.TemporaryDirectory() as tmp, patch.object(federation, "capture") as capture,
              patch("state_access.ROOT", Path(tmp).resolve() / "repo") as repo):
            repo.mkdir()
            inputs, output = (Path(tmp).resolve() / f"{name}.json" for name in ("in", "out"))
            inputs.write_text(json.dumps(self.config))
            self.assertEqual(0, federation.main(["prepare", str(inputs), "--output", str(output)]))
            self.assertEqual(self.trust, json.loads(output.read_bytes()))
            with self.assertRaises(FileExistsError):
                federation.write_new(output, {})
            with self.assertRaises(ValueError):
                federation.write_new(repo / "trust.json", self.trust)
            capture.assert_not_called()

    def test_rejects_ambiguous_input_and_other_git_checkouts(self):
        with tempfile.TemporaryDirectory() as tmp, patch("sys.stderr", new_callable=io.StringIO):
            root = Path(tmp).resolve()
            source, output = root / "in.json", root / "trust.json"
            source.write_text('{"trusted_ref":"refs/heads/main",' + json.dumps(self.config)[1:])
            self.assertEqual(1, federation.main(["prepare", str(source), "--output", str(output)]))
            self.assertFalse(output.exists())
            (root / ".git").mkdir()
            with self.assertRaises(ValueError):
                federation.write_new(output, self.trust)

    def test_release_uses_a_separate_principal_and_only_the_release_environment(self):
        config = self.config | dict(trusted_ref="environment:azure-release", release_client_id=guid(6),
                                    release_principal_id=guid(7))
        mode, trust = federation.expected(config)
        self.assertEqual("release", mode)
        self.assertEqual("repo:late4dtrain@52351969/route66@889549186:environment:azure-release", trust["subject"])
        self.assertEqual("route66-azure-release", trust["name"])
        for change in (dict(release_client_id=None), dict(release_client_id=guid(3)), dict(release_principal_id=guid(4)),
                       dict(repository_id="*"), dict(tenant_id=guid(0)), dict(owner_id="01")):
            with self.assertRaises(ValueError):
                federation.expected(config | change)
        for ref in ("refs/tags/v1.0.0", "environment:nuget", "environment:azure-release:dev", "refs/pull/3/merge", "refs/heads/feature", "refs/tags/v*", "refs/tags/v1.0.0-",
                    "refs/tags/v1.01.1", "refs/tags/v1.0.0-..", "refs/tags/v1.0.0+build"):
            with self.subTest(ref=ref), self.assertRaises(ValueError):
                federation.expected(config | dict(trusted_ref=ref))

    def test_interactive_audit_only_uses_reads(self):
        for action, responses in (("audit-empty", self.lookups),
                                  ("audit-before-grants", self.lookups[:-1] + [[self.trust]]),
                                  ("audit-trust", self.lookups[:-2] + [[self.trust]])):
            with self.subTest(action=action), patch.object(federation, "read", side_effect=responses) as read:
                federation.audit(self.config, action=action)
                self.assertEqual(len(responses), read.call_count)
                self.assertEqual(read.call_args_list[0].args, (
                    "gh", "api", "--hostname", "github.com", "--method", "GET", "repos/late4dtrain/route66"))
                roles = [call.args for call in read.call_args_list if call.args[:2] == ("az", "role")]
                self.assertEqual([] if action == "audit-trust" else [(
                    "az", "role", "assignment", "list", "--subscription", guid(2), "--assignee-object-id", guid(4),
                    "--all", "--include-inherited", "--fill-principal-name", "false",
                    "--fill-role-definition-name", "false", "-o", "json")], roles)
                for call in read.call_args_list:
                    self.assertTrue(any(verb in call.args for verb in ("show", "list", "GET", "get")))
                    self.assertFalse(set(call.args) & {"create", "delete", "update", "POST", "PUT", "PATCH"})

    def test_pre_grant_cli_refuses_existing_ambiguous_or_unavailable_roles_without_leaking_details(self):
        for roles in ([], [dict(scope="private-scope")], None, {"value": [], "nextLink": "private-url"},
                      subprocess.CalledProcessError(1, "private-command")):
            responses = self.lookups[:-2] + [roles, [self.trust]]
            with (self.subTest(roles=roles), patch.object(federation, "read", side_effect=responses),
                  patch.object(federation, "private_path", side_effect=lambda p: p),
                  patch.object(Path, "read_bytes", return_value=json.dumps(self.config).encode()),
                  patch("sys.stdout", new_callable=io.StringIO) as out,
                  patch("sys.stderr", new_callable=io.StringIO) as err):
                result = federation.main(["audit-before-grants", "operator.json"])
                self.assertEqual(0 if roles == [] else 1, result)
                if result == 0:
                    self.assertIn("No visible role assignments in the selected subscription", out.getvalue())
                else:
                    self.assertEqual("", out.getvalue())
                    self.assertIn("Federation check failed", err.getvalue())
                for marker in ("private-", guid(2), guid(4)):
                    self.assertNotIn(marker, out.getvalue() + err.getvalue())

    def test_pre_grant_audit_checks_the_release_principal_for_the_release_environment(self):
        settings = self.config | dict(trusted_ref="environment:azure-release", release_client_id=guid(6),
                                      release_principal_id=guid(7))
        responses = copy.deepcopy(self.lookups)
        for obj in responses[2:4]:
            obj.update(appId=guid(6), displayName="route66-github-azure-release")
        responses[3]["id"] = guid(7)
        responses[-1] = [federation.expected(settings)[1]]
        with patch.object(federation, "read", side_effect=responses) as read:
            federation.audit(settings, action="audit-before-grants")
            query = read.call_args_list[-2].args
            self.assertEqual(guid(7), query[query.index("--assignee-object-id") + 1])

    def test_operator_cannot_substitute_different_immutable_ids(self):
        for change in (dict(owner_id="52351970"), dict(repository_id="889549187"), dict(owner_id=52351969)):
            with self.subTest(change=change), patch.object(federation, "read") as read:
                config = self.config | change
                with self.assertRaises(ValueError):
                    federation.expected(config)
                with self.assertRaises(ValueError):
                    federation.audit(config, action="audit-empty")
                read.assert_not_called()

    def test_wrong_repository_blocks_all_audits_before_azure_reads(self):
        for change in (dict(private=True), dict(visibility="private"), dict(archived=True), dict(fork=True),
                       dict(full_name="another/route66"), dict(default_branch="dev"), dict(owner=dict(id=42)),
                       dict(id=101), dict(owner={})):
            for action in federation.AUDITS:
                with self.subTest(change=change, action=action), patch.object(
                        federation, "read", return_value=self.lookups[0] | change) as read:
                    with self.assertRaises(ValueError):
                        federation.audit(self.config, action=action)
                    read.assert_called_once()

    def test_cross_tenant_alternate_access_and_ambiguous_results_block_initial_approval(self):
        for i, change in ((1, dict(tenantId=guid(13))), (1, dict(id=guid(14))),
                          (2, dict(requiredResourceAccess=[{}])), (2, dict(requiredResourceAccess=None)),
                          (2, dict(passwordCredentials=[{}])), (2, dict(displayName="route66-github-oidc-proof")),
                          (3, dict(id=guid(52))), (3, dict(accountEnabled=False)), (4, dict(value=[{}])),
                          (5, dict(value=[{}])), (6, {"@odata.nextLink": "more"}), (7, [{}]), (8, [self.trust])):
            responses = copy.deepcopy(self.lookups)
            responses[i] = responses[i] | change if isinstance(change, dict) else change
            with self.subTest(index=i), patch.object(federation, "read", side_effect=responses), self.assertRaises(ValueError):
                federation.audit(self.config, action="audit-empty")
        with patch.dict(os.environ, GITHUB_ACTIONS="true"), patch.object(federation, "read") as read:
            with self.assertRaises(ValueError):
                federation.audit(self.config, action="audit-empty")
            read.assert_not_called()

    def test_trust_audit_rejects_unexpected_or_additional_federations(self):
        for credentials in ([], [self.trust, self.trust], [self.trust | dict(subject="repo:example/other")],
                            [self.trust | dict(claimsMatchingExpression="*")], [self.trust | dict(audiences=[])]):
            for action, checks in (("audit-trust", self.lookups[:-2]), ("audit-before-grants", self.lookups[:-1])):
                with (self.subTest(action=action, credentials=credentials),
                      patch.object(federation, "read", side_effect=checks + [credentials]), self.assertRaises(ValueError)):
                    federation.audit(self.config, action=action)
