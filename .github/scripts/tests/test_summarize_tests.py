import tempfile
import unittest
from pathlib import Path

from summarize_tests import summary


class SummaryTests(unittest.TestCase):
    def test_only_aggregate_outcomes_reach_the_job_summary(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder)
            for index, outcome in enumerate(("Passed", "Failed", "NotExecuted", "private-outcome")):
                (path / f"private-{index}.trx").write_text(
                    '<TestRun xmlns="urn:example"><Results>'
                    f'<UnitTestResult outcome="{outcome}" testName="private-name">'
                    '<Output><StdOut>private-content</StdOut></Output>'
                    '</UnitTestResult></Results></TestRun>')
            report = summary(path)
            self.assertIn("| 4 | 1 | 1 | 1 | 1 |", report)
            self.assertNotIn("private", report)

    def test_missing_results_cannot_be_reported_as_success(self):
        with tempfile.TemporaryDirectory() as folder, self.assertRaises(ValueError):
            summary(Path(folder))
