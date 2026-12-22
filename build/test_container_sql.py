import tempfile
import unittest
from pathlib import Path
from xml.etree import ElementTree as ET

import container_sql


class ContainerSqlTests(unittest.TestCase):
    since = "2026-01-01T10:00:00Z"

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.directory = Path(folder.name)
        self.roots = {}
        self.rows = []
        for execution, ((case, arguments), outcome) in enumerate(container_sql.expected_cases()):
            assembly = case.split(".Tests.")[0] + ".Tests"
            root = self.roots.setdefault(assembly, ET.Element("TestRun", id=assembly))
            suite, method = case.rsplit(".", 1)
            # InlineAutoData can emit many provider/variant rows for one ID.
            if root.find(f"UnitTest[@id='{case}']") is None:
                unit = ET.SubElement(root, "UnitTest", id=case, storage=f"bin/{assembly}.dll")
                ET.SubElement(unit, "TestMethod", className=suite, name=method)
            if method in ("ConcurrentOutboxInitializersCreateOnlyMissingIndexes",
                          "Deadline_QuarantineAndResumeFenceCompetingWorkers"):
                arguments += ", id: 01234567-89ab-cdef-0123-456789abcdef"
            self.rows.append(ET.SubElement(root, "UnitTestResult", testId=case, executionId=str(execution),
                                           testName=f"{case}({arguments})", outcome=outcome,
                                           startTime="2026-01-01T10:01:15Z", endTime="2026-01-01T10:01:20Z"))
        # A filtered solution run includes empty files for unselected projects.
        self.roots["empty"] = ET.Element("TestRun", id="empty")
        for root in self.roots.values():
            ET.SubElement(root, "Times", start="2026-01-01T10:01:00Z", finish="2026-01-01T10:02:00Z")
            summary = ET.SubElement(root, "ResultSummary", outcome="Completed")
            rows = root.findall("UnitTestResult")
            passed = str(sum(row.get("outcome") == "Passed" for row in rows))
            ET.SubElement(summary, "Counters", total=str(len(rows)), passed=passed, executed=passed,
                          failed="0", aborted="0", notExecuted="0", error="0", timeout="0")

    def verify(self, *, full=False):
        for name, root in self.roots.items():
            ET.ElementTree(root).write(self.directory / (name + ".trx"), encoding="utf-8")
        return container_sql.verify(self.directory, self.since, full=full)

    def enable_full_suite(self):
        # One unrelated component case shares a class with the selected SQL rows.
        root = self.roots["Late4dTrain.Route66.Recovery.Tests"]
        unit = ET.SubElement(root, "UnitTest", id="extra", storage=root.find("UnitTest").get("storage"))
        ET.SubElement(unit, "TestMethod", className="Late4dTrain.Route66.Recovery.Tests.RecoveryStoreTests",
                      name="InMemoryStorePreservesDeliveryAndFencesExpiredClaims")
        ET.SubElement(root, "UnitTestResult", testId="extra", executionId="extra", testName="other case",
                      startTime="2026-01-01T10:01:10Z", endTime="2026-01-01T10:01:20Z", outcome="Passed")
        for row in self.rows:
            row.set("outcome", "Passed")
        for root in self.roots.values():
            self.set_passing_counts(root)

    @staticmethod
    def set_passing_counts(root):
        count = str(len(root.findall("UnitTestResult")))
        root.find("ResultSummary/Counters").attrib.update(total=count, passed=count, executed=count)

    def test_only_sql_cases_count_and_all_shared_theories_are_selected(self):
        self.assertEqual(85, self.verify())
        self.assertEqual(115, len(self.rows))
        self.assertEqual(6, len(self.roots) - 1)
        self.assertIn("Category=Integration", container_sql.FILTER)
        for suite in container_sql.SHARED:
            self.assertIn(suite.rsplit(".", 1)[1], container_sql.FILTER)

    def test_full_run_requires_every_sql_variant_even_when_the_other_cases_pass(self):
        self.enable_full_suite()
        self.assertEqual(115, self.verify(full=True))
        root = self.roots["Late4dTrain.Route66.Inbox.Tests"]
        root.remove(next(row for row in root.findall("UnitTestResult") if "dropPending:" in row.get("testName")))
        self.set_passing_counts(root)
        with self.assertRaises(ValueError):
            self.verify(full=True)

    def test_full_run_requires_the_shared_postgresql_and_mongodb_cases_to_pass(self):
        self.enable_full_suite()
        root = self.roots["Late4dTrain.Route66.Recovery.Tests"]
        for provider in ("POSTGRESQL", "MONGODB"):
            row = next(row for row in root.findall("UnitTestResult") if provider in row.get("testName"))
            row.set("outcome", "NotExecuted")
            root.find("ResultSummary/Counters").attrib.update(passed="6", executed="6")
            with self.subTest(provider=provider), self.assertRaises(ValueError):
                self.verify(full=True)
            row.set("outcome", "Passed")

    def test_both_runs_require_sql_fixtures_for_each_generic_saga_contract(self):
        for full in (False, True):
            if full:
                self.enable_full_suite()
            for fixture, count in (("SqlServerSagaStateStoreFixture", 40), ("SqlServerSagaStoreSchemaFixture", 2)):
                argument = "fixture: " + fixture + " { }"
                matching = [row for row in self.rows if argument in row.get("testName")]
                self.assertEqual(count, len(matching))
                row = next(row for row in matching if row.get("testName").endswith("(" + argument + ")"))
                original = row.get("testName")
                for replacement in ("", argument.replace("SqlServer", "InMemory")):
                    row.set("testName", original.replace(argument, replacement))
                    with self.subTest(full=full, fixture=fixture, replacement=replacement), self.assertRaises(ValueError):
                        self.verify(full=full)
                row.set("testName", original)

    def test_missing_sibling_or_duplicate_variant_cannot_hide_behind_other_passes(self):
        for marker in ("commit: ", "dropPending: ", "useOutbox: ", "first: ", "version: "):
            a, b = [row for row in self.rows if marker in row.get("testName")][:2]
            with self.subTest(marker=marker), self.assertRaises(ValueError):
                original = b.get("testName")
                b.set("testName", a.get("testName"))
                self.verify()
            b.set("testName", original)
        root = self.roots["Late4dTrain.Route66.Recovery.Tests"]
        root.remove(next(row for row in root.findall("UnitTestResult") if "MONGODB" in row.get("testName")))
        root.find("ResultSummary/Counters").set("total", "5")
        with self.assertRaises(ValueError):
            self.verify()

    def test_requires_fresh_unique_results_matching_the_assembly_and_summary(self):
        root = self.roots["Late4dTrain.Route66.Inbox.Tests"]
        for element, key, value in (
            (root, "id", "empty"),
            (root.find("UnitTest"), "storage", "Other.Tests.dll"),
            (root.find("UnitTest/TestMethod"), "className", "Late4dTrain.Route66.Inbox.Tests.Unknown"),
            (root.find("Times"), "start", "2026-01-01T09:59:00Z"),
            (root.find("ResultSummary"), "outcome", "Aborted"),
            (root.find("ResultSummary/Counters"), "total", "0"),
            (self.rows[0], "executionId", self.rows[1].get("executionId")),
            (self.rows[0], "startTime", self.since),
            (self.rows[0], "outcome", "Failed"),
            (self.rows[0], "outcome", "NotExecuted"),
            (self.rows[1], "outcome", "Passed"),
        ):
            with self.subTest(key=key, value=value), self.assertRaises(ValueError):
                original = element.get(key)
                element.set(key, value)
                self.verify()
            element.set(key, original)

    def test_only_the_other_provider_can_be_skipped_even_with_accurate_pass_counts(self):
        sql, sibling = self.rows[:2]
        self.assertIn("ROUTE66_SQLSERVER", sql.get("testName"))
        self.assertIn("ROUTE66_POSTGRESQL", sibling.get("testName"))
        sql.set("outcome", "NotExecuted")
        sibling.set("outcome", "Passed")
        with self.assertRaises(ValueError):
            self.verify()

    def test_empty_partial_and_malformed_evidence_fail_without_leaking_values(self):
        with self.assertRaises(ValueError):
            container_sql.verify(self.directory, self.since)
        self.roots.pop("Late4dTrain.Route66.Sagas.Tests")
        with self.assertRaises(ValueError):
            self.verify()
        self.rows[0].set("startTime", "private-diagnostic-value")
        with self.assertRaises(ValueError) as failure:
            self.verify()
        self.assertNotIn("private-diagnostic-value", str(failure.exception))
