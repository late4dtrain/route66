import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import dependency_audit as audit
import smoke_packages


class DependencyAuditTests(unittest.TestCase):
    def setUp(self):
        self.project = Path("Tables.Standard.csproj").resolve()
        graph = {
            "adapter": ("Adapter/1.0.0", {"type": "package", "dependencies": {"System.Text.Json": "10.0.10"}}),
            "system.text.json": ("System.Text.Json/10.0.10", {"type": "package"}),
        }
        self.projects = {self.project: {"netstandard2.1": (graph, ["Adapter"])}}
        self.entry = {"path": str(self.project)}
        self.data = {"version": 1, "parameters": "--vulnerable --include-transitive", "sources": [audit.FEED],
                     "projects": [self.entry]}

    def finding(self, severity):
        self.entry["frameworks"] = [{"framework": "netstandard2.1", "transitivePackages": [{
            "id": "System.Text.Json", "resolvedVersion": "10.0.10",
            "vulnerabilities": [{"severity": severity,
                                 "advisoryurl": "https://github.com/advisories/GHSA-jhxf-6qff-p2jg"}],
        }]}]

    def run_report(self, expected_status, command=None):
        command = command or subprocess.CompletedProcess([], 0, json.dumps(self.data), "")
        with tempfile.TemporaryDirectory() as tmp, patch("builtins.print"), \
                patch.object(audit, "inventory", return_value=self.projects), \
                patch.object(subprocess, "check_output", return_value="10.0.405"), \
                patch.object(subprocess, "run", return_value=command):
            path = Path(tmp) / "report.json"
            if expected_status == "passed":
                audit.audit(path, [self.project], {})
            else:
                with self.assertRaises(audit.AuditError):
                    audit.audit(path, [self.project], {})
            result = json.loads(path.read_text(encoding="utf-8"))
            self.assertEqual(expected_status, result["status"])
            self.assertNotIn(tmp, str(result))
            self.assertNotIn("private response", str(result))
            return result

    def test_successful_cli_exit_does_not_clear_a_high_or_critical_transitive_finding(self):
        for severity, status in (("High", "blocked"), ("Critical", "blocked"),
                                 ("Moderate", "passed"), ("Low", "passed")):
            with self.subTest(severity=severity):
                self.finding(severity)
                result = self.run_report(status)
                self.assertEqual(["Adapter/1.0.0", "System.Text.Json/10.0.10"], result["findings"][0]["path"])

    def test_direct_package_is_also_checked(self):
        self.finding("Critical")
        framework = self.entry["frameworks"][0]
        framework["topLevelPackages"] = framework.pop("transitivePackages")
        self.projects[self.project]["netstandard2.1"][1].append("System.Text.Json")
        self.assertEqual(["System.Text.Json/10.0.10"], self.run_report("blocked")["findings"][0]["path"])

    def test_clean_framework_is_listed_even_when_nuget_omits_findings(self):
        self.projects[self.project]["netstandard2.1"][0]["system.text.json"] = (
            "System.Text.Json/10.0.16", {"type": "package"})
        result = self.run_report("passed")
        self.assertEqual([{"project": self.project.name, "target": "netstandard2.1", "packages": 2}], result["targets"])
        smoke_packages.check_json_version("10.0.16")
        smoke_packages.check_json_version("11.0.1")
        for value in ("10.0.15", "11.0.0", "10.0.16-preview", "unknown"):
            with self.subTest(value=value), self.assertRaises(smoke_packages.release.ReleaseError):
                smoke_packages.check_json_version(value)

    def test_unavailable_feed_and_malformed_reports_fail_closed(self):
        for code, body, stderr in ((1, "", "private response"), (0, "{", ""), (0, "{}", ""),
                                   (0, json.dumps(self.data), "NU1900 private response")):
            self.run_report("incomplete", subprocess.CompletedProcess([], code, body, stderr))
        self.data["logs"] = [{"level": "warning", "message": "private response"}]
        self.run_report("incomplete")

    def test_missing_duplicated_or_unexpected_project_fails(self):
        for projects in ([], [self.entry, self.entry], [{"path": "unknown.csproj"}]):
            self.data["projects"] = projects
            self.run_report("incomplete")

    def test_project_diagnostics_or_unrecognised_collections_cannot_look_clean(self):
        for change in ({"logs": [{"message": "private response"}]}, {"framework": []},
                       {"topLevelPackages": [{"vulnerabilities": [{"severity": "critical"}]}]}):
            with self.subTest(change=change), patch.dict(self.entry, change):
                self.run_report("incomplete")
        self.finding("moderate")
        self.entry["frameworks"] *= 2
        self.run_report("incomplete")

    def test_incomplete_restore_cannot_be_reported_as_no_vulnerable_packages(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            project = root / "Example.csproj"
            project.touch()
            solution = root / "Example.slnx"
            solution.write_text('<Solution><Project Path="Example.csproj"/></Solution>', encoding="utf-8")
            assets = root / "obj" / "project.assets.json"
            assets.parent.mkdir()
            graph = {"project": {"restore": {"projectPath": str(project), "frameworks": {"net10.0": {}}},
                                 "frameworks": {"net10.0": {"dependencies": {"Adapter": {}}}}},
                     "targets": {"net10.0": {}}}
            for change in ({}, {"Adapter/1.0.0": {"type": "package", "dependencies": {"Omitted": "1.0.0"}}}):
                graph["targets"]["net10.0"] = change
                assets.write_text(json.dumps(graph), encoding="utf-8")
                with self.subTest(change=change), self.assertRaises(audit.AuditError):
                    audit.inventory(solution)

    def test_unknown_severity_and_missing_flags_fail(self):
        self.finding("new")
        self.run_report("incomplete")
        self.data["parameters"] = "--vulnerable"
        self.run_report("incomplete")

    def test_ambiguous_report_metadata_is_incomplete(self):
        for broken in ({"version": True}, {"logs": {}}, {"logs": None}):
            with patch.dict(self.data, broken):
                self.run_report("incomplete")
        ambiguous = '{"projects": [], ' + json.dumps(self.data)[1:]
        self.run_report("incomplete", subprocess.CompletedProcess([], 0, ambiguous, ""))
