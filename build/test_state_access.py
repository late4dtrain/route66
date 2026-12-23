import io
import json
import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import state_access


SUBSCRIPTION = "abcdef01-1111-2222-3333-444444444444"
PRINCIPAL = "12345678-9999-8888-7777-666666666666"
SETTINGS = dict(subscription_id=SUBSCRIPTION, principal_id=PRINCIPAL, resource_group="state-group",
                storage_account="stateaccount", container="shared-state")
SCOPE = (f"/subscriptions/{SUBSCRIPTION}/resourceGroups/state-group/providers/Microsoft.Storage/"
         "storageAccounts/stateaccount/blobServices/default/containers/shared-state")
BLOBS = "Microsoft.Storage/storageAccounts/blobServices/containers/blobs"


class StateAccessTests(unittest.TestCase):
    def test_review_binds_one_container_one_principal_and_only_read_write(self):
        item = state_access.review(**SETTINGS)
        definition, assignment = item["roleDefinition"], item["roleAssignment"]
        role = definition["body"]["properties"]
        self.assertEqual([SCOPE], role["assignableScopes"])
        self.assertEqual([dict(actions=[], notActions=[], notDataActions=[],
                               dataActions=[BLOBS + "/read", BLOBS + "/write"])], role["permissions"])
        self.assertTrue(assignment["id"].startswith(SCOPE + "/providers/Microsoft.Authorization/roleAssignments/"))
        grant = assignment["body"]["properties"]
        self.assertEqual(definition["id"], grant["roleDefinitionId"])
        self.assertEqual("ServicePrincipal", grant["principalType"])
        self.assertEqual(PRINCIPAL, grant["principalId"])
        other = state_access.review(**(SETTINGS | dict(principal_id="aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")))
        self.assertEqual(definition, other["roleDefinition"])
        self.assertNotEqual(assignment["id"], other["roleAssignment"]["id"])

    def test_resource_path_and_request_prefix_guards_are_separate_and_conjunctive(self):
        item = state_access.review(**SETTINGS)
        self.assertEqual(f"route66/{SUBSCRIPTION}/", item["prefix"])
        grant = item["roleAssignment"]["body"]["properties"]
        self.assertEqual("2.0", grant["conditionVersion"])
        read, listing, write = grant["condition"].split("\nAND\n")
        for guard in (read, listing, write):
            self.assertIn("isHnsEnabled] BoolEquals false", guard)
            self.assertIn("AND @Resource[Microsoft.Storage/storageAccounts/blobServices/containers:name] "
                          "StringEquals 'shared-state'", guard)
            self.assertEqual(1, guard.count(" OR "))
        path = f"@Resource[{BLOBS}:path] StringStartsWith 'route66/{SUBSCRIPTION}/'"
        prefix = f"@Request[{BLOBS}:prefix] StringStartsWith 'route66/{SUBSCRIPTION}/'"
        check = f"ActionMatches{{'{BLOBS}/read'}}"
        self.assertIn(f"!({check} AND NOT SubOperationMatches{{'Blob.List'}}) OR (", read)
        self.assertIn(f"!({check} AND SubOperationMatches{{'Blob.List'}}) OR (", listing)
        self.assertIn(f"!(ActionMatches{{'{BLOBS}/write'}}) OR (", write)
        self.assertIn("AND " + path, read)
        self.assertIn("AND " + path, write)
        self.assertIn("AND " + prefix, listing)

    def test_changing_container_requires_a_new_role_and_assignment(self):
        original = state_access.review(**SETTINGS)
        changed = state_access.review(**(SETTINGS | dict(container="different-state")))
        for key in ("roleDefinition", "roleAssignment"):
            self.assertNotEqual(original[key]["id"], changed[key]["id"])
        definition = changed["roleDefinition"]
        scope = SCOPE.replace("shared-state", "different-state")
        self.assertEqual([scope], definition["body"]["properties"]["assignableScopes"])
        grant = changed["roleAssignment"]["body"]["properties"]
        self.assertEqual(definition["id"], grant["roleDefinitionId"])
        self.assertEqual(3, grant["condition"].count("StringEquals 'different-state'"))
        self.assertNotIn("shared-state", json.dumps(changed))

    def test_no_caller_supplied_condition_role_prefix_or_fallback(self):
        for change in (dict(subscription_id=SUBSCRIPTION.upper()), dict(subscription_id=SUBSCRIPTION + "/"),
                       dict(principal_id=SUBSCRIPTION), dict(principal_id="00000000-0000-0000-0000-000000000000"),
                       dict(container="some' OR true"), dict(container="parent--child"), dict(storage_account="*"),
                       dict(resource_group="state/other"), dict(prefix="route66/"), dict(condition=None),
                       dict(role="owner"), dict(allow_shared_key=True)):
            with self.subTest(change=change), self.assertRaises((TypeError, ValueError)):
                state_access.review(**(SETTINGS | change))

    def setUp(self):
        self.enterContext(patch.dict(os.environ))
        for name in ("GITHUB_ACTIONS", "ACTIONS_ID_TOKEN_REQUEST_URL"):
            os.environ.pop(name, None)
        self.directory = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.input = self.directory / "settings.json"
        self.output = self.directory / "review.json"
        self.input.write_text(json.dumps(SETTINGS), encoding="utf-8")
        self.args = ["--prepare-review", "--input", str(self.input), "--output", str(self.output)]

    def test_operator_opt_in_is_mandatory_and_files_never_overwritten(self):
        with patch("sys.stderr", new_callable=io.StringIO), self.assertRaises(SystemExit):
            state_access.main(self.args[1:])
        with patch.dict(os.environ, GITHUB_ACTIONS="true"), self.assertRaises(SystemExit):
            state_access.main(self.args)
        self.assertFalse(self.output.exists())
        with patch("sys.stdout", new_callable=io.StringIO) as log:
            state_access.main(self.args)
            self.assertNotIn(SUBSCRIPTION, log.getvalue())
        self.assertEqual(state_access.review(**SETTINGS), json.loads(self.output.read_text(encoding="utf-8")))
        self.assertEqual(state_access.review_bytes(**SETTINGS), self.output.read_bytes())
        if os.name == "posix":
            self.assertEqual(0, self.output.stat().st_mode & 0o077)
        self.output.write_text("keep", encoding="utf-8")
        with self.assertRaises(SystemExit):
            state_access.main(self.args)
        self.assertEqual("keep", self.output.read_text(encoding="utf-8"))

    def test_rejects_ambiguous_input_and_repository_paths(self):
        self.input.write_text('{"container":"different",' + json.dumps(SETTINGS)[1:], encoding="utf-8")
        with self.assertRaises(SystemExit):
            state_access.main(self.args)
        self.assertFalse(self.output.exists())
        (self.directory / ".git").touch()
        for path in (self.output, Path("review.json"), state_access.ROOT / "review.json"):
            with self.subTest(path=path), self.assertRaises(ValueError):
                state_access.private_path(path)
