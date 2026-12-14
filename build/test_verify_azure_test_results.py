import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


SCRIPT = Path(__file__).with_name("verify_azure_test_results.py")
CLASSES = ("ServiceBusNamespaceTests", "AzureTableSagaStateStoreTests", "AzureTableSagaStoreSchemaTests")


class VerifyAzureResultsTests(unittest.TestCase):
    def check_results(self, outcomes):
        with tempfile.TemporaryDirectory() as directory:
            definitions = "".join(
                f'<UnitTest id="{i}"><TestMethod className="Example.{name}, Assembly"/></UnitTest>'
                for i, name in enumerate(CLASSES)
            )
            results = "".join(
                f'<UnitTestResult testId="{i}" outcome="{outcome}"/>'
                for i, outcome in enumerate(outcomes)
            )
            Path(directory, "results.trx").write_text(
                f'<TestRun xmlns="urn:test"><TestDefinitions>{definitions}</TestDefinitions><Results>{results}</Results></TestRun>',
                encoding="utf-8",
            )
            return subprocess.run([sys.executable, str(SCRIPT), directory], capture_output=True, text=True)

    def test_all_classes_pass(self):
        self.assertEqual(0, self.check_results(["Passed"] * 3).returncode)

    def test_missing_class_fails(self):
        self.assertNotEqual(0, self.check_results(["Passed"] * 2).returncode)

    def test_skipped_class_fails(self):
        self.assertNotEqual(0, self.check_results(["Passed", "NotExecuted", "Passed"]).returncode)


if __name__ == "__main__":
    unittest.main()
