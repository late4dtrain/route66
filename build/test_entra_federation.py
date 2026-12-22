import copy
import json
import os
import tempfile
import unittest
import uuid
from pathlib import Path
from unittest.mock import patch

import entra_federation as federation
from release import ReleaseError


def guid(n):
    return str(uuid.UUID(int=n))


class FederationTests(unittest.TestCase):
    def setUp(self):
        self.enterContext(patch.dict(os.environ, clear=True))
        self.config = dict(owner_id="42", repository_id="101", trusted_ref="refs/heads/main",
                           tenant_id=guid(1), subscription_id=guid(2),
                           main_client_id=guid(3), main_principal_id=guid(4))
        self.trust = dict(name="route66-main", issuer="https://token.actions.githubusercontent.com",
                          subject="repo:late4dtrain@42/route66@101:ref:refs/heads/main",
                          audiences=["api://AzureADTokenExchange"])
        app = dict(appId=guid(3), id=guid(5), displayName="route66-github-azure-ci", keyCredentials=[],
                   passwordCredentials=[], signInAudience="AzureADMyOrg", requiredResourceAccess=[],
                   web=dict(redirectUris=[]), spa=dict(redirectUris=[]), publicClient=dict(redirectUris=[]))
        sp = dict(appId=guid(3), id=guid(4), displayName=app["displayName"], accountEnabled=True,
                  appOwnerOrganizationId=guid(1), servicePrincipalType="Application",
                  keyCredentials=[], passwordCredentials=[])
        self.lookups = [dict(id=101, owner=dict(id=42), full_name="late4dtrain/route66",
                             private=True, default_branch="main"),
                        dict(tenantId=guid(1), id=guid(2), user={"type": "user"}, environmentName="AzureCloud"),
                        app, sp, dict(value=[]), dict(value=[]), dict(value=[]), [], []]

    def test_prepare_uses_no_cli_and_refuses_existing_or_repository_paths(self):
        with (tempfile.TemporaryDirectory() as tmp, patch.object(federation, "capture") as capture,
              patch.object(federation, "ROOT", Path(tmp).resolve() / "repo")):
            federation.ROOT.mkdir()
            inputs, output = (Path(tmp).resolve() / f"{name}.json" for name in ("in", "out"))
            inputs.write_text(json.dumps(self.config))
            self.assertEqual(0, federation.main(["prepare", str(inputs), "--output", str(output)]))
            self.assertEqual(self.trust, json.loads(output.read_bytes()))
            with self.assertRaises(FileExistsError):
                federation.write_new(output, {})
            with self.assertRaises(ValueError):
                federation.write_new(federation.ROOT / "trust.json", self.trust)
            capture.assert_not_called()

    def test_release_has_its_own_principal_and_exact_subject_per_tag(self):
        config = self.config | dict(trusted_ref="refs/tags/v1.0.0-pre", release_client_id=guid(6),
                                    release_principal_id=guid(7))
        mode, trust = federation.expected(config)
        self.assertEqual("release", mode)
        self.assertEqual("repo:late4dtrain@42/route66@101:ref:refs/tags/v1.0.0-pre", trust["subject"])
        other = federation.expected(config | dict(trusted_ref="refs/tags/v1.0.0"))[1]
        self.assertNotEqual(trust["name"], other["name"])
        for change in (dict(release_client_id=guid(3)), dict(release_principal_id=guid(4)),
                       dict(repository_id="*"), dict(tenant_id=guid(0)), dict(owner_id="01")):
            with self.assertRaises(ValueError):
                federation.expected(config | change)
        for ref in ("refs/pull/3/merge", "refs/heads/feature", "refs/tags/v*", "refs/tags/v1.0.0-",
                    "refs/tags/v1.01.1", "refs/tags/v1.0.0-..", "refs/tags/v1.0.0+build"):
            with self.subTest(ref=ref), self.assertRaises((ValueError, ReleaseError)):
                federation.expected(config | dict(trusted_ref=ref))

    def test_interactive_audit_only_uses_reads(self):
        for configured in (False, True):
            responses = self.lookups[:-2] + [[self.trust]] if configured else self.lookups
            with patch.object(federation, "read", side_effect=responses) as read:
                federation.audit(self.config, configured=configured)
                for call in read.call_args_list:
                    self.assertTrue(any(verb in call.args for verb in ("show", "list", "GET", "get")))
                    self.assertFalse(set(call.args) & {"create", "delete", "update", "POST", "PUT", "PATCH"})

    def test_cross_tenant_alternate_access_and_ambiguous_results_block_initial_approval(self):
        for i, change in ((0, dict(private=False)), (0, dict(id=102)), (1, dict(tenantId=guid(13))),
                          (2, dict(passwordCredentials=[{}])), (2, dict(displayName="route66-github-oidc-proof")),
                          (3, dict(id=guid(52))), (3, dict(accountEnabled=False)), (4, dict(value=[{}])),
                          (5, dict(value=[{}])), (6, {"@odata.nextLink": "more"}), (7, [{}]), (8, [self.trust])):
            responses = copy.deepcopy(self.lookups)
            responses[i] = responses[i] | change if isinstance(change, dict) else change
            with self.subTest(index=i), patch.object(federation, "read", side_effect=responses), self.assertRaises(ValueError):
                federation.audit(self.config, configured=False)
        with patch.dict(os.environ, GITHUB_ACTIONS="true"), patch.object(federation, "read") as read:
            with self.assertRaises(ValueError):
                federation.audit(self.config, configured=False)
            read.assert_not_called()

    def test_trust_audit_rejects_unexpected_or_additional_federations(self):
        for credentials in ([], [self.trust, self.trust], [self.trust | dict(subject="repo:example/other")],
                            [self.trust | dict(claimsMatchingExpression="*")], [self.trust | dict(audiences=[])]):
            with patch.object(federation, "read", side_effect=self.lookups[:-2] + [credentials]), self.assertRaises(ValueError):
                federation.audit(self.config, configured=True)
