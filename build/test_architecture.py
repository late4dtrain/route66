"""Package boundaries that must hold independently of the installed store or transport."""

import re
import unittest
from xml.etree import ElementTree

import release


class PackageBoundaries(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.projects = release.read_projects()

    def test_production_friends_are_released_together(self):
        tests = {path.stem for path in release.SOURCE.glob("*.Tests/*.Tests.csproj")}
        for project in self.projects.values():
            xml = ElementTree.parse(project.path)
            for friend in xml.findall(".//InternalsVisibleTo"):
                name = friend.attrib["Include"]
                if name not in tests:
                    with self.subTest(project=project.name, friend=name):
                        self.assertIn(name, self.projects)
                        self.assertEqual(project.component, self.projects[name].component)

    def test_feature_runtimes_only_reference_core(self):
        drivers = {"Npgsql", "Microsoft.Data.SqlClient", "MongoDB.Driver", "Azure.Data.Tables"}
        for feature in ("Inbox", "Outbox", "Sagas"):
            with self.subTest(feature=feature):
                project = self.projects[release.PREFIX + feature]
                self.assertEqual((release.PREFIX + "Core",), project.references)
                xml = ElementTree.parse(project.path)
                packages = {p.attrib["Include"] for p in xml.findall(".//PackageReference")}
                self.assertFalse(packages & (drivers | {"Microsoft.Extensions.Hosting.Abstractions"}))

    def test_shared_execution_does_not_select_named_features(self):
        feature = re.compile(r"\b\w*(?:Inbox|Outbox|Saga|ReceiptMode|ReceiptSelection)\w*\b")
        for suffix in ("Core", "Extensions.Microsoft.DependencyInjection"):
            project = self.projects[release.PREFIX + suffix]
            self.assertTrue(all(self.projects[ref].component == "core" for ref in project.references))
            for path in project.path.parent.rglob("*.cs"):
                if {"bin", "obj"}.isdisjoint(path.relative_to(project.path.parent).parts):
                    with self.subTest(file=path.name):
                        self.assertNotRegex(path.read_text(encoding="utf-8-sig"), feature)

    def test_all_libraries_are_in_the_solution(self):
        paths = ElementTree.parse(release.SOURCE / "Route66.slnx").findall(".//Project")
        included = {(release.SOURCE / item.attrib["Path"]).resolve() for item in paths}
        self.assertFalse({p.path.resolve() for p in self.projects.values()} - included)
