"""Guard the read-only offline integration path without starting any containers."""

import re
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[1]
WORKFLOW = (ROOT / ".github/workflows/integration-tests.yml").read_text(encoding="utf-8")
JOB = WORKFLOW.split("\n  offline:", 1)[1].split("\n  provision:", 1)[0]
ACTION = (ROOT / ".github/actions/offline-integration/action.yml").read_text(encoding="utf-8")


class OfflineIntegrationTests(unittest.TestCase):
    def test_only_validated_offline_job_invokes_the_action_on_the_checked_out_revision(self):
        self.assertIn("needs: validate\n    if: inputs.azure == false", JOB)
        self.assertIn("permissions:\n      contents: read\n    runs-on: ubuntu-24.04", JOB)
        self.assertIn("timeout-minutes: 60", JOB)
        self.assertRegex(JOB, r"actions/checkout@[a-f0-9]{40}\s")
        self.assertIn("ref: ${{ github.sha }}\n          persist-credentials: false", JOB)
        self.assertEqual(["actions/checkout", "./.github/actions/offline-integration"],
                         re.findall(r"uses: ([^@\s]+)", JOB))
        self.assertIn("sql_server: ${{ toJSON(inputs.sql_server) }}", JOB)
        self.assertIn("using: composite", ACTION)
        self.assertRegex(ACTION, r"actions/setup-dotnet@[a-f0-9]{40}\s")
        self.assertEqual(ACTION.count("      run:"), ACTION.count("      shell: bash"))
        self.assertNotRegex(JOB + ACTION, r"secrets\.|github\.token|GH_TOKEN|id-token:|: write|continue-on-error")

    def test_false_is_never_a_truthy_sql_opt_in_and_verification_uses_the_same_input(self):
        self.assertIn('[[ "$SQL_SERVER" == true || "$SQL_SERVER" == false ]]', ACTION)
        self.assertEqual(2, ACTION.count("SQL_SERVER: ${{ inputs.sql_server }}"))
        sql = ACTION.split("- name: Start SQL Server\n", 1)[1].split("\n    - name:", 1)[0]
        self.assertTrue(sql.startswith("      if: inputs.sql_server == 'true'\n"))
        self.assertEqual(1, ACTION.count("ACCEPT_EULA=Y"))
        self.assertIn("ACCEPT_EULA=Y", sql)
        self.assertIn("CREATE DATABASE route66_tests", sql)
        self.assertIn("checks=(--integration --azurite)", ACTION)
        self.assertIn('if [[ "$SQL_SERVER" == true ]]; then checks+=(--sql-server); fi', ACTION)
        self.assertIn('verify_azure_test_results.py test-results "${checks[@]}"', ACTION)
        self.assertNotRegex(ACTION, r"(?m)^        (?!SQL_SERVER:).*\$\{\{ inputs\.")

    def test_loopback_services_replica_set_and_required_readiness_are_preserved(self):
        ports = re.findall(r"docker run .*? -p (\S+)", ACTION)
        expected = [f"127.0.0.1:{port}:{port}" for port in (5672, 5432, 27017, 1433, 10002)]
        self.assertCountEqual(expected, ports)
        self.assertNotIn('eval "$', ACTION)
        for service in ("rabbitmq", "postgres", "mongo", "azurite"):
            self.assertIn("wait_for " + service + " ", ACTION)
        self.assertLess(ACTION.index("rs.initiate"), ACTION.index("isWritablePrimary"))
        for feature in ("INBOX", "OUTBOX"):
            self.assertIn(f"ROUTE66_{feature}_MONGODB_CONNECTION_STRING: "
                          "mongodb://localhost:27017/?replicaSet=route66&directConnection=true", ACTION)

    def test_mask_generated_credentials_and_summarise_even_on_failure_without_raw_artifacts(self):
        for value in ("password", "account_key"):
            self.assertIn('echo "::add-mask::$' + value + '"', ACTION)
        self.assertNotRegex(ACTION, r"(?m)^\s*docker (?:run|exec) .*\$(?:password|account_key)\b")
        self.assertIn("id: tests", ACTION)
        self.assertIn('dotnet test src/Route66.slnx --configuration Release --logger trx --results-directory '
                      'test-results > "$RUNNER_TEMP/route66-tests.log" 2>&1', ACTION)
        self.assertIn("if: always() && steps.tests.outcome != 'skipped'", ACTION)
        self.assertIn('summarize_tests.py test-results >> "$GITHUB_STEP_SUMMARY"', ACTION)
        self.assertNotIn("upload-artifact", ACTION)
