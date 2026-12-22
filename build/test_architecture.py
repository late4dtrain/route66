"""Package boundaries that must hold independently of the installed store or transport."""

import re
import unittest
from xml.etree import ElementTree

import release
import smoke_packages


class PackageBoundaries(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.projects = release.read_projects()

    def test_json_security_floor_and_table_driver_are_scoped_to_the_provider(self):
        cases = {name: (set(refs), drivers) for name, refs, drivers in smoke_packages.consumers(self.projects)}
        self.assertEqual(({smoke_packages.TABLES}, {"Azure.Data.Tables"}), cases["Tables.Standard"])
        self.assertEqual(({smoke_packages.TABLES, release.PREFIX + "Outbox.Extensions.Microsoft.DependencyInjection",
                           release.PREFIX + "Serialization.SystemTextJson"}, {"Azure.Data.Tables"}), cases["Tables.Combined"])
        for project in self.projects.values():
            packages = {p.get("Include"): p.get("Version") for p in ElementTree.parse(project.path).findall(".//PackageReference")}
            if project.name == smoke_packages.TABLES:
                self.assertEqual(smoke_packages.JSON_MINIMUM, packages["System.Text.Json"])
                self.assertIn("Azure.Data.Tables", packages)
            else:
                self.assertNotIn("Azure.Data.Tables", packages)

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

    def test_each_package_matches_the_documented_dependency_direction(self):
        # Define these edges independently of the projects used to pack and restore.
        # A mistaken dependency can otherwise appear in both the expected and actual graph.
        di = "Extensions.Microsoft.DependencyInjection"
        serializer = "Serialization.SystemTextJson"
        expected = {
            "Core": ("core", set()),
            di: ("core", {"Core"}),
            serializer: ("core", {"Core"}),
            "Outbox.EntityFrameworkCore": ("outbox-efcore", {"Outbox"}),
            "Operations": ("operations", {"Core"}),
            "Operations." + di: ("operations", {"Operations"}),
            "Operations.AspNetCore": ("operations-aspnetcore", {"Operations"}),
            "Operations.Recovery": ("operations-recovery", {"Operations", "Recovery"}),
        }
        for transport, component in (("Direct", "direct"), ("RabbitMq", "rabbitmq"), ("AzureServiceBus", "servicebus")):
            expected[transport] = (component, {"Core"} if transport == "Direct" else {"Core", serializer})
            expected[transport + "." + di] = (component, {transport, "Core", di})
        for feature in ("Inbox", "Outbox", "Sagas", "Recovery"):
            registration = feature + "." + di
            expected[feature] = (feature.lower(), {"Core"})
            expected[registration] = (feature.lower(), {feature, di})
            for provider in ("PostgreSql", "SqlServer", "MongoDb"):
                expected[feature + "." + provider] = (feature.lower() + "-" + provider.lower(), {feature, registration})
        expected["Sagas.AzureTableStorage"] = ("sagas-azuretables", {"Sagas", "Sagas." + di})

        self.assertEqual({release.PREFIX + name for name in expected}, set(self.projects))
        for name, (component, dependencies) in expected.items():
            with self.subTest(package=name):
                project = self.projects[release.PREFIX + name]
                self.assertEqual(component, project.component)
                self.assertEqual({release.PREFIX + dep for dep in dependencies}, set(project.references))

    def test_feature_and_provider_dependencies_exclude_sibling_features(self):
        for feature in ("inbox", "outbox", "sagas", "recovery"):
            self.assertEqual({"core"}, release.dependencies_of(feature, self.projects))
            providers = ["postgresql", "sqlserver", "mongodb"]
            if feature == "sagas":
                providers.append("azuretables")
            for provider in providers:
                component = feature + "-" + provider
                with self.subTest(component=component):
                    self.assertEqual({"core", feature}, release.dependencies_of(component, self.projects))

    def test_only_owning_packages_reference_their_driver_broker_or_host(self):
        brokers = {"RabbitMq": "RabbitMQ.Client", "AzureServiceBus": "Azure.Messaging.ServiceBus"}
        hosted = {feature + ".Extensions.Microsoft.DependencyInjection"
                  for feature in ("Inbox", "Outbox", "Sagas", "Recovery", "Operations", *brokers)}
        restricted = set(smoke_packages.DRIVERS.values()) | set(brokers.values()) | smoke_packages.HOSTING
        for project in self.projects.values():
            name = project.name.removeprefix(release.PREFIX)
            expected = set()
            if name in brokers:
                expected.add(brokers[name])
            if name in hosted:
                expected.add("Microsoft.Extensions.Hosting.Abstractions")
            provider = name.split(".")[-1]
            if provider in smoke_packages.DRIVERS:
                expected.add(smoke_packages.DRIVERS[provider])
            with self.subTest(package=name):
                packages = {p.attrib["Include"] for p in ElementTree.parse(project.path).iter("PackageReference")}
                self.assertEqual(expected, packages & restricted)

    def test_only_the_intended_providers_compile_shared_relational_sources(self):
        linked = {}
        for provider in ("SqlServer", "PostgreSql"):
            receipt = {"*.cs", provider + "/*.cs"}
            linked["Inbox." + provider] = receipt
            linked["Outbox." + provider] = receipt | {"Outbox/*.cs"}
            linked["Sagas." + provider] = {"ConnectionFactory.cs"}
            linked["Recovery." + provider] = {"Recovery/*.cs"}
        for project in self.projects.values():
            name = project.name.removeprefix(release.PREFIX)
            with self.subTest(package=name):
                self.assertCountEqual([":(glob)src/Shared/Relational/" + path for path in linked.get(name, ())],
                                      project.linked_inputs)

    def test_every_package_has_a_consumer_with_no_other_route66_reference(self):
        standalone = {refs[0] for _, refs, _ in smoke_packages.consumers(self.projects) if len(refs) == 1}
        self.assertEqual(set(self.projects), standalone)

    def test_live_token_helpers_stay_with_their_integration_suites(self):
        sql = {"Inbox", "Outbox", "Outbox.EntityFrameworkCore", "Recovery", "Operations", "Sagas"}
        azure = {"AzureServiceBus", "Sagas"}
        for helper, suites in (("SqlTestDatabase", sql), ("LiveAzureCredential", azure),
                               ("LiveAccessToken", sql | azure)):
            with self.subTest(helper=helper):
                expected = {release.PREFIX + name + ".Tests" for name in suites}
                actual = {path.stem for path in release.SOURCE.glob("*/*.csproj")
                          if any(item.get("Include", "").replace("\\", "/") == f"../Testing/{helper}.cs"
                                 for item in ElementTree.parse(path).iter("Compile"))}
                self.assertEqual(expected, actual)

    def test_operations_is_opt_in_and_the_web_adapter_alone_requires_aspnet(self):
        runtime = release.PREFIX + "Operations"
        di = runtime + ".Extensions.Microsoft.DependencyInjection"
        web = runtime + ".AspNetCore"
        bridge = runtime + ".Recovery"
        for name, project in self.projects.items():
            with self.subTest(package=name):
                xml = ElementTree.parse(project.path)
                frameworks = {i.attrib["Include"] for i in xml.findall(".//FrameworkReference")}
                self.assertEqual({"Microsoft.AspNetCore.App"} if name == web else set(), frameworks)
                if name not in (web, di, bridge):
                    self.assertFalse(any(r.startswith(runtime) for r in project.references))
                if name in (runtime, bridge):
                    self.assertFalse(xml.findall(".//PackageReference"))
        consumers = {n: set(refs) for n, refs, _ in smoke_packages.consumers(self.projects)}
        self.assertEqual({web}, consumers["Operations.Web"])
        self.assertEqual({runtime}, consumers["Operations.Runtime"])
        self.assertEqual({di, release.PREFIX + "Outbox.PostgreSql"}, consumers["Operations.Provider"])
        self.assertEqual({di, web, bridge, smoke_packages.RECOVERY + ".PostgreSql", smoke_packages.RECOVERY_BROKER},
                         consumers["Operations.Host"])

    def test_smoke_consumers_cover_recovery_in_isolation_and_in_a_broker_application(self):
        consumers = {name: (set(references), drivers)
                     for name, references, drivers in smoke_packages.consumers(self.projects)}
        recovery = release.PREFIX + "Recovery"
        self.assertEqual(({recovery}, set()), consumers["Recovery.Runtime"])
        self.assertEqual(({recovery + ".Extensions.Microsoft.DependencyInjection"}, set()), consumers["Recovery"])
        for provider in ("SqlServer", "PostgreSql", "MongoDb"):
            self.assertEqual(({recovery + "." + provider}, {smoke_packages.DRIVERS[provider]}),
                             consumers["Recovery." + provider])
        postgres = {release.PREFIX + name + ".PostgreSql" for name in ("Inbox", "Outbox", "Sagas", "Recovery")}
        self.assertEqual((postgres | {smoke_packages.RECOVERY_BROKER}, {"Npgsql"}), consumers["Recovery.RabbitMq"])

    def test_named_subscribers_retain_independent_broker_and_store_dependencies(self):
        consumers = {name: (set(refs), drivers) for name, refs, drivers in smoke_packages.consumers(self.projects)}
        for name, broker, driver in (("RabbitMq", smoke_packages.RECOVERY_BROKER, "PostgreSql"),
                                     ("ServiceBus", smoke_packages.SESSION_BROKER, "SqlServer")):
            with self.subTest(broker=name):
                self.assertEqual(({broker, smoke_packages.RECOVERY + "." + driver}, {smoke_packages.DRIVERS[driver]}),
                                 consumers["Events." + name])
                for package in (broker, broker.split(".Extensions.")[0]):
                    self.assertFalse(any(ref.startswith(smoke_packages.RECOVERY) for ref in self.projects[package].references))

    def test_only_the_optional_outbox_adapter_depends_on_ef_core(self):
        adapter = self.projects[smoke_packages.EF_ADAPTER]
        self.assertEqual("outbox-efcore", adapter.component)
        self.assertEqual((release.PREFIX + "Outbox",), adapter.references)
        self.assertEqual({"outbox", "core"}, release.dependencies_of(adapter.component, self.projects))
        for project in self.projects.values():
            with self.subTest(project=project.name):
                xml = ElementTree.parse(project.path)
                packages = {p.attrib["Include"] for p in xml.findall(".//PackageReference")}
                if project == adapter:
                    self.assertEqual("net10.0", xml.findtext("PropertyGroup/TargetFramework"))
                    self.assertEqual({"Microsoft.EntityFrameworkCore.Relational"}, packages)
                else:
                    self.assertNotIn(adapter.name, project.references)
                    self.assertFalse({p for p in packages if "entityframeworkcore" in p.lower()})

    def test_shared_execution_does_not_select_named_features(self):
        feature = re.compile(r"\b\w*(?:Inbox|Outbox|Saga|ReceiptMode|ReceiptSelection)\w*\b"
                             r"|\b(?:IRecoveryStore|RecoveryDispatcher|RecoveryPolicy|UseRecovery)\b")
        for suffix in ("Core", "Extensions.Microsoft.DependencyInjection"):
            project = self.projects[release.PREFIX + suffix]
            self.assertTrue(all(self.projects[ref].component == "core" for ref in project.references))
            for path in project.path.parent.rglob("*.cs"):
                if {"bin", "obj"}.isdisjoint(path.relative_to(project.path.parent).parts):
                    with self.subTest(file=path.name):
                        self.assertNotRegex(path.read_text(encoding="utf-8-sig"), feature)

    def test_capacity_preserves_optional_transport_and_driver_boundaries(self):
        consumers = {name: (set(packages), drivers) for name, packages, drivers in smoke_packages.consumers(self.projects)}
        for name, broker in (("RabbitMq", smoke_packages.RECOVERY_BROKER), ("ServiceBus", smoke_packages.SESSION_BROKER)):
            self.assertEqual(({broker}, set()), consumers["Capacity." + name])
        solution = ElementTree.parse(release.SOURCE / "Route66.slnx")
        paths = {(release.SOURCE / item.attrib["Path"]).resolve() for item in solution.findall(".//Project")}
        for name in ("Route66.Perf", "Route66.Perf.Tests"):
            path = release.SOURCE.parent / "perf" / name / (name + ".csproj")
            self.assertIn(path.resolve(), paths)
            self.assertEqual("false", ElementTree.parse(path).findtext(".//IsPackable"))
            self.assertNotIn(name, self.projects)
        core = self.projects[release.PREFIX + "Core"].path.parent
        for folder in ("Capacity", "Batching", "Abstractions", "Querying"):
            for path in (core / folder).rglob("*.cs"):
                self.assertNotRegex(path.read_text(encoding="utf-8-sig"), r"RabbitMQ\.Client|Azure\.Messaging\.ServiceBus")

    def test_all_libraries_are_in_the_solution(self):
        paths = ElementTree.parse(release.SOURCE / "Route66.slnx").findall(".//Project")
        included = {(release.SOURCE / item.attrib["Path"]).resolve() for item in paths}
        self.assertFalse({p.path.resolve() for p in self.projects.values()} - included)
