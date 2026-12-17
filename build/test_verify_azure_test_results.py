import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("verify_azure_test_results.py")
CLASSES = ("ServiceBusNamespaceTests", "AzureTableSagaStateStoreTests", "AzureTableSagaStoreSchemaTests")
BROKER_SUITES = ("RabbitMqEntityCreationBrokerTests", "RabbitMqLoggingBrokerTests")
MIXED = (
    "RabbitMqTelemetryTests/SendingAndReceiving_ThroughTheBroker_IsOneTrace",
    "MongoDbSagaStoreIndexTests/TheResendersQuery_ReadsTheUnsentIndexInsteadOfScanningTheCollection",
)
SERVICES = (
    *CLASSES[1:], *BROKER_SUITES, *MIXED, "RabbitMqBrokerTests", "RabbitMqReceiveBrokerTests", "RabbitMqQueryBrokerTests",
    "MongoDbSagaStateStoreTests", "MongoDbSagaStoreSchemaTests", "MongoDbInboxTests", "MongoDbOutboxTests",
    "MongoDbOutboxConcurrencyTests",
    "PostgreSqlReceiptTests", "PostgreSqlNestedDeliveryTests", "PostgreSqlSagaStateStoreTests", "PostgreSqlSagaStoreSchemaTests", "PostgreSqlSerializerTests",
    "RelationalInboxTests/ROUTE66_POSTGRESQL", "RelationalOutboxTests/ROUTE66_POSTGRESQL",
    "SqlServerSagaWriteTests", "SqlServerReceiptTests", "SqlServerSagaStateStoreTests", "SqlServerSagaStoreSchemaTests",
    "RelationalInboxTests/ROUTE66_SQLSERVER", "RelationalOutboxTests/ROUTE66_SQLSERVER",
)


class VerifyAzureResultsTests(unittest.TestCase):
    def check_results(self, outcomes, classes=CLASSES, *args):
        with tempfile.TemporaryDirectory() as directory:
            definitions = "".join(
                f'<UnitTest id="{i}"><TestMethod className="Example.{name.partition("/")[0]}, Assembly" '
                f'name="{name.partition("/")[2]}"/></UnitTest>'
                for i, name in enumerate(classes)
            )
            results = "".join(
                f'<UnitTestResult testId="{i}" outcome="{outcome}" testName="{classes[i]}"/>'
                for i, outcome in enumerate(outcomes)
            )
            Path(directory, "results.trx").write_text(
                f'<TestRun xmlns="urn:test"><TestDefinitions>{definitions}</TestDefinitions><Results>{results}</Results></TestRun>',
                encoding="utf-8",
            )
            return subprocess.run([sys.executable, str(SCRIPT), directory, *args], capture_output=True, text=True)

    def test_all_classes_pass(self):
        self.assertEqual(0, self.check_results(["Passed"] * 3).returncode)

    def test_missing_class_fails(self):
        self.assertNotEqual(0, self.check_results(["Passed"] * 2).returncode)

    def test_skipped_class_fails(self):
        self.assertNotEqual(0, self.check_results(["Passed", "NotExecuted", "Passed"]).returncode)

    def test_integration_checks_azurite_and_only_enabled_sql_engines(self):
        args = ("--integration", "--azurite")
        outcomes = ["NotExecuted" if "SQLSERVER" in name or "SqlServer" in name else "Passed" for name in SERVICES]
        self.assertEqual(0, self.check_results(outcomes, SERVICES, *args).returncode)
        failed = self.check_results(outcomes, SERVICES, *args, "--sql-server")
        self.assertNotEqual(0, failed.returncode)
        self.assertIn("RelationalInboxTests/SQLSERVER", failed.stderr)
        outcomes[SERVICES.index("MongoDbOutboxTests")] = "NotExecuted"
        self.assertNotEqual(0, self.check_results(outcomes, SERVICES, *args).returncode)

    def test_integration_requires_service_bus_by_default(self):
        outcomes = ["Passed"] * len(SERVICES)
        failed = self.check_results(outcomes, SERVICES, "--integration")
        self.assertNotEqual(0, failed.returncode)
        self.assertIn("ServiceBusNamespaceTests", failed.stderr)
        passed = self.check_results(outcomes + ["Passed"], (*SERVICES, CLASSES[0]), "--integration", "--sql-server")
        self.assertEqual(0, passed.returncode, passed.stderr)

    def test_broker_setup_and_logging_are_required(self):
        classes = [name for name in SERVICES if name not in BROKER_SUITES]
        failed = self.check_results(["Passed"] * len(classes), classes, "--integration", "--azurite")
        self.assertNotEqual(0, failed.returncode)
        for name in BROKER_SUITES:
            self.assertIn(name, failed.stderr)

    def test_passing_component_method_cannot_mask_missing_or_skipped_integration_method(self):
        for method in MIXED:
            for skipped in (False, True):
                with self.subTest(method=method, skipped=skipped):
                    classes = [name for name in SERVICES if name != method]
                    classes.append(method.partition("/")[0] + "/ComponentMethod")
                    outcomes = ["Passed"] * len(classes)
                    if skipped:
                        classes.append(method)
                        outcomes.append("NotExecuted")
                    failed = self.check_results(outcomes, classes, "--integration", "--azurite")
                    self.assertNotEqual(0, failed.returncode)
                    self.assertIn(method, failed.stderr)


if __name__ == "__main__":
    unittest.main()
