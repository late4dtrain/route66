"""Exercise ACI lifecycle boundaries without contacting Azure."""

import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import Mock, call, patch
from zipfile import ZipFile

import azure_aci as aci
from azure_plan import resource_ids


class AciTests(unittest.TestCase):
    def setUp(self):
        self.record = dict(deployment="ci-1-1", release="manual", candidate="a" * 40, created=100,
                           expires=7300, location="uksouth",
                           resources=resource_ids("1" * 8 + "-1111-1111-1111-" + "1" * 12, "rg-tests", "ci-1-1"))
        self.scope = Mock(account="backend")
        self.group = aci.specification(self.record, "private-download", "private-create", "digest", "binding")
        self.props = self.group["properties"]
        self.services = self.props["containers"]
        self.group["id"] = self.record["resources"]["aci"]
        self.scope.management.return_value = self.group
        self.enterContext(patch.object(aci.time, "sleep"))
        self.enterContext(patch.object(aci, "utc", return_value=200))

    def test_group_is_isolated_and_only_the_launcher_can_transfer_files(self):
        self.assertEqual(self.group["location"], "uksouth")
        self.assertEqual(self.group["tags"]["run"], "ci-1-1")
        self.assertEqual(set(self.props), {"containers", "osType", "restartPolicy"})
        self.assertNotIn("identity", self.group)
        self.assertEqual(self.props["restartPolicy"], "Never")
        self.assertEqual({s["name"] for s in self.services}, {"sql", "rabbit", "mongo", "postgres", "sdk"})
        for item in self.services:
            props = item["properties"]
            self.assertNotIn("ports", props)
            self.assertRegex(props["image"], r"@sha256:[a-f0-9]{64}$")
            self.assertTrue(all(set(v) == {"name", "secureValue"} for v in props["environmentVariables"]))
            self.assertEqual("private-" in json.dumps(item), item["name"] == "sdk")
        self.assertNotEqual(self.group["properties"], aci.specification(
            self.record, "private-download", "private-create", "digest", "binding")["properties"])

    def test_monitor_requires_successful_launcher_without_waiting_for_servers_to_exit(self):
        status = {"state": "Terminated", "exitCode": 0}
        self.services[-1]["properties"]["instanceView"] = {"currentState": status}
        aci.monitor(self.scope, self.record, 201)
        for change in (dict(ipAddress={"ip": "unexpected"}), dict(provisioningState="Failed"),
                       dict(containers=self.services[:-1]), dict(restartPolicy="Always")):
            with patch.dict(self.props, change), self.assertRaises(ValueError):
                aci.monitor(self.scope, self.record, 201)
        for change in (dict(image="untrusted"), dict(ports=[{"port": 1433}]), dict(resources={"requests": {}})):
            with patch.dict(self.services[0]["properties"], change), self.assertRaises(ValueError):
                aci.monitor(self.scope, self.record, 201)
        status["exitCode"] = 1
        with self.assertRaises(ValueError):
            aci.monitor(self.scope, self.record, 201)
        with self.assertRaises(TimeoutError):
            aci.monitor(self.scope, self.record, 200)

    def test_failure_diagnostics_report_only_known_stages_before_deletion(self):
        for code, stage in ((29, "RabbitMq"), (42, "upload forbidden"), (50, "bundle download"),
                            (137, "process killed"), (99, "launcher startup")):
            status = dict(state="Terminated", exitCode=code, detailStatus="private signed URL")
            self.services[-1]["properties"]["instanceView"] = {"currentState": status}
            with patch("builtins.print") as log, self.assertRaises(ValueError):
                aci.monitor(self.scope, self.record, 201)
            log.assert_called_once_with(f"::error::ACI sdk failed at {stage} (exit {code}).", flush=True)

    def test_runner_exit_codes_match_the_public_project_labels(self):
        source = (Path(__file__).resolve().parents[3] / "build/aci-runner/Program.cs").read_text()
        for code in range(20, 30):
            self.assertIn(f'Route66.{aci.FAILURES[code]}.Tests" => {code},', source)

    def test_removal_is_scoped_and_requires_confirmed_absence(self):
        with patch.object(aci, "mutate") as change:
            self.scope.inventory.side_effect = ValueError("foreign tags")
            with self.assertRaises(ValueError):
                aci.remove(self.scope, self.record)
            change.assert_not_called()
            self.scope.inventory.side_effect = [{"aci"}, {"aci"}, {"namespace"}]
            aci.remove(self.scope, self.record)
            change.assert_called_once_with(self.scope, self.record["resources"]["aci"])
            self.scope.inventory.side_effect = None
            self.scope.inventory.return_value = {"aci"}
            with self.assertRaises(TimeoutError):
                aci.remove(self.scope, self.record)

    def test_transfer_requires_user_delegation_and_exact_blob_permission(self):
        with patch.object(aci, "blob") as blob:
            with self.assertRaises(ValueError):
                aci.capability("account", "results", "w", 500)
            blob.assert_not_called()
            for name, permission in (("suite", "r"), ("results", "c")):
                token = f"sp={permission}&sr=b&skoid=user&spr=https&sig=synthetic&se=1970-01-01T00%3A08%3A00Z"
                blob.return_value = token.encode()
                self.assertTrue(aci.capability("account", name, permission, 500).endswith(token))
                for bad in ("sp=rw", "sr=c", "spr=http", "skoid="):
                    blob.return_value = (token + "&" + bad).encode() if not bad.endswith("=") else token.replace(
                        "skoid=user", bad).encode()
                    with self.assertRaises(ValueError):
                        aci.capability("account", name, permission, 500)

    def test_probe_prefers_create_and_only_falls_back_on_permission_mismatch(self):
        for denied in (False, True):
            with self.subTest(denied=denied), patch.object(aci, "blob") as blob, \
                    patch.object(aci.http.client, "HTTPSConnection") as https:
                blob.side_effect = lambda _, op, *args: ((
                    "sp=" + args[args.index("--permissions") + 1] +
                    "&sr=b&skoid=user&spr=https&sig=synthetic&se=1970-01-01T00%3A08%3A00Z"
                ).encode() if op == "generate-sas" else b"")
                responses = [Mock(status=201, getheader=Mock(return_value='"probe-version"'))]
                if denied:
                    responses.insert(0, Mock(status=403, getheader=Mock(return_value="AuthorizationPermissionMismatch")))
                connection = https.return_value
                connection.getresponse.side_effect = responses
                url = aci.result_capability("account", 500)
                self.assertIn("/route66-aci/results?sp=" + ("w" if denied else "c") + "&", url)
                self.assertEqual(1 + int(denied), connection.request.call_count)
                for invocation in connection.request.call_args_list:
                    method, path, _, headers = invocation.args
                    self.assertEqual(method, "PUT")
                    self.assertTrue(path.startswith("/route66-aci/results?"))
                    self.assertEqual(headers["If-None-Match"], "*")
                self.assertEqual(blob.call_args, call("account", "delete", "--name", "results",
                                                     "--if-match", '"probe-version"'))

    def test_probe_does_not_expand_access_or_delete_on_an_unexpected_response(self):
        for status, code in ((403, "AuthenticationFailed"), (403, None), (401, "AuthorizationPermissionMismatch"),
                             (409, None), (412, None), (201, None)):
            with self.subTest(status=status, code=code), patch.object(aci, "blob") as blob, \
                    patch.object(aci, "capability", return_value="https://account.blob.core.windows.net/route66-aci/results?sp=c") as sign, \
                    patch.object(aci.http.client, "HTTPSConnection") as https:
                response = https.return_value.getresponse.return_value
                response.status = status
                response.getheader.return_value = code
                with self.assertRaises(ValueError):
                    aci.result_capability("account", 500)
                sign.assert_called_once_with("account", "results", "c", 500, create_denied=False)
                blob.assert_not_called()

    def test_signed_transfer_must_expire_within_the_current_attempt(self):
        base = "sp=c&sr=b&skoid=user&spr=https&sig=synthetic"
        for suffix in ("", "&se=", "&se=invalid", "&se=1970-01-01T00:08:00",
                       "&se=1970-01-01T00:03:20Z", "&se=1970-01-01T00:08:21Z",
                       "&se=1970-01-01T00:08Z&se=1970-01-01T00:09Z"):
            with self.subTest(suffix=suffix), patch.object(aci, "blob", return_value=(base + suffix).encode()), \
                    self.assertRaises(ValueError):
                aci.capability("account", "results", "c", 500)

    def test_stale_unbound_or_unsafe_archive_is_rejected_before_parsing(self):
        for binding, name in (("old", "0.trx"), ("current", "../0.trx"), ("current", "other.trx")):
            with tempfile.TemporaryDirectory() as directory:
                path = Path(directory) / "bundle"
                with ZipFile(path, "w") as z:
                    z.writestr("binding", binding)
                    z.writestr(name, "test")
                with self.assertRaises(ValueError):
                    aci.verify_archive(path, "current", "now")

    def test_even_an_interrupted_create_checks_the_inventory_for_cleanup(self):
        self.scope.inventory.return_value = {"namespace", "storage"}
        with (tempfile.TemporaryDirectory() as directory, patch.dict(aci.os.environ, TERRAFORM_DEADLINE="4000"),
              patch.object(aci, "capture", return_value=b'{"created":true}'), patch.object(aci, "blob"),
              patch.object(aci, "capability", return_value="signed"),
              patch.object(aci, "result_capability", return_value="signed"),
              patch.object(aci, "mutate", side_effect=TimeoutError), patch.object(aci, "remove") as cleanup):
            path = Path(directory) / "suite"
            path.write_bytes(b"private")
            with self.assertRaises(TimeoutError):
                aci.run(self.scope, self.record, path)
            cleanup.assert_called_once_with(self.scope, self.record)
