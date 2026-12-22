import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

import release
import smoke_packages


PREFIX = "Late4dTrain.Route66."


class ReleaseTests(unittest.TestCase):
    """Small project and package graphs. No tags, network access or checkout changes."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve()
        self.src = self.root / "src"
        self.enterContext(patch.multiple(release, REPOSITORY=self.root, SOURCE=self.src))
        self.git = self.enterContext(patch.object(release, "git"))
        self.git.side_effect = self.history
        self.tags = {"core": "core/v1.2.3", "feature": "feature/v2.0.0"}
        self.changes = ""

    def history(self, command, *args):
        if command == "tag":
            self.assertEqual(args[-2:], ("--merged", "HEAD"))
            return self.tags.get(args[1].split("/")[0], "")
        self.assertEqual(command, "diff")
        return self.changes

    def project(self, name, component, *references, items=""):
        path = self.src / (PREFIX + name) / (PREFIX + name + ".csproj")
        path.parent.mkdir(parents=True, exist_ok=True)
        refs = "".join(
            f"<ProjectReference Include='../{PREFIX}{ref}/{PREFIX}{ref}.csproj' />"
            for ref in references
        )
        path.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup>
                <Route66Component>{component}</Route66Component>
                <PackageTags>tests</PackageTags>
                <Description>{name}</Description>
            </PropertyGroup>
            <ItemGroup>{refs}{items}</ItemGroup>
        </Project>""", encoding="utf-8-sig")
        return path

    def test_xml_discovery_and_planning_use_the_latest_merged_release_of_each_dependency(self):
        self.project("Core", "core")
        self.project("Feature", "feature", "Core", items="<!-- <ProjectReference Include=\"Bad.csproj\"/> -->")
        self.project("Provider", "provider", "Feature")
        self.tags["core"] = "core/v1.10.1 core/v1.9.1 core/v1.10.1-rc.5 core/vbad"
        plan = release.plan("provider/v3.1.0")
        self.assertEqual(plan["versions"], "core=1.10.1 feature=2.0.0 provider=3.1.0")
        self.assertEqual(plan["projects"], f"src/{PREFIX}Provider/{PREFIX}Provider.csproj")

    def test_invalid_tags_and_unknown_components_fail(self):
        self.project("Core", "core")
        for tag in ("core/v01.2.3", "core/1.2.3", "core/v1.0", "unknown/v1.0.0"):
            with self.subTest(tag=tag), self.assertRaises(release.ReleaseError):
                release.plan(tag)

    def test_dependency_must_be_released_current_and_stable_for_a_stable_release(self):
        self.project("Core", "core")
        self.project("Feature", "feature", "Core")
        self.tags.clear()
        with self.assertRaisesRegex(release.ReleaseError, "never been released"):
            release.plan("feature/v1.0.0")
        self.tags["core"] = "core/v1.0.0-rc.1"
        with self.assertRaisesRegex(release.ReleaseError, "prerelease"):
            release.plan("feature/v1.0.0")
        self.assertIn("core=1.0.0-rc.1", release.plan("feature/v1.0.0-rc.2")["versions"])
        self.changes = "src/Shared/Relational/Command.cs"
        with self.assertRaisesRegex(release.ReleaseError, "has changed"):
            release.plan("feature/v1.0.0-rc.2")

    def test_linked_globs_and_build_files_are_tracked_even_after_source_deletion(self):
        for name, separator in (("One", "/"), ("Two", "\\")):
            include = "../Shared/Relational/*.cs".replace("/", separator)
            self.project(name, name.lower(), items=f'<Compile Include="{include}" Link="Shared/%(Filename).cs" />')
        for project in release.read_projects().values():
            release.changed_since(f"{project.component}/v1.0.0", [project])
            args = self.git.call_args.args
            self.assertIn(":(glob)src/Shared/Relational/*.cs", args)
            self.assertIn("LICENSE", args)
            self.assertIn("src/Directory.Build.props", args)
            self.assertIn("src/Directory.Build.targets", args)
            self.assertIn(f":(exclude)src/{project.name}/README.md", args)

    def test_bad_or_missing_component_fails(self):
        for component in ("", "bad/name", "Feature"):
            self.project("Feature", component)
            with self.subTest(component=component), self.assertRaises(release.ReleaseError):
                release.read_projects()

    def test_non_packable_projects_are_skipped_but_references_to_them_fail(self):
        self.project("Core", "core")
        tests = self.project("Tests", "tests")
        tests.write_text("<Project><PropertyGroup><IsPackable>false</IsPackable></PropertyGroup></Project>")
        self.assertEqual([PREFIX + "Core"], list(release.read_projects()))
        self.project("Feature", "feature", "Tests")
        with self.assertRaisesRegex(release.ReleaseError, "unpackaged"):
            release.read_projects()

    def test_duplicate_references_fail(self):
        self.project("Core", "core")
        self.project("Feature", "feature", "Core", "Core")
        with self.assertRaisesRegex(release.ReleaseError, "Duplicate reference"):
            release.read_projects()

    def test_unknown_conditional_and_package_references_are_not_silently_ignored(self):
        self.project("Core", "core")
        for item in (
            '<ProjectReference Include="missing.csproj" />',
            f'<ProjectReference Include="wrong/{PREFIX}Core.csproj" />',
            f'<ProjectReference Condition="true" Include="../{PREFIX}Core/{PREFIX}Core.csproj" />',
            f'<PackageReference Include="{PREFIX}Core" Version="1.0.0" />',
            '<Compile Include="$(Source)/Helpers.cs" />',
        ):
            self.project("Feature", "feature", items=item)
            with self.subTest(item=item), self.assertRaises(release.ReleaseError):
                release.read_projects()

    def test_project_cycle_within_one_component_fails(self):
        self.project("Feature", "feature", "Feature.DI")
        self.project("Feature.DI", "feature", "Feature")
        with self.assertRaisesRegex(release.ReleaseError, "cycle"):
            release.read_projects()

    def test_component_cycle_fails_even_when_projects_are_acyclic(self):
        self.project("Core", "core")
        self.project("Feature", "feature", "Core")
        self.project("Core.DI", "core", "Feature")
        with self.assertRaisesRegex(release.ReleaseError, "cycle"):
            release.read_projects()

    def package(self, name, version, **dependencies):
        with zipfile.ZipFile(self.root / f"{name}.nupkg", "w") as archive:
            edges = "".join(f'<dependency id="{PREFIX}{key}" version="{value}" />'
                            for key, value in dependencies.items())
            archive.writestr(f"{name}.nuspec", f"""<package xmlns="urn:nuget">
                <metadata><id>{PREFIX}{name}</id><version>{version}</version>
                <dependencies><group>{edges}<dependency id="Driver" version="4.0.0"/></group></dependencies>
                </metadata></package>""")

    def test_verification_requires_exact_direct_edges_including_same_component(self):
        self.enterContext(patch("builtins.print"))
        self.project("Core", "core")
        self.project("Feature", "feature", "Core")
        self.project("Feature.DI", "feature", "Feature")
        self.package("Feature", "2.0.0", Core="1.2.3")
        plan = release.plan("feature/v2.0.0")
        with self.assertRaises(release.ReleaseError):
            release.verify(plan, self.root, False)
        self.package("Feature.DI", "2.0.0", Feature="2.0.0")
        with patch.object(release, "is_on_nuget_org", return_value=True) as published:
            release.verify(plan, self.root, True)
            published.assert_called_once_with(PREFIX + "Core", "1.2.3")
        for edges in ({}, {"Feature": "2.1.0"}, {"Feature": "2.0.0", "Extra": "1.0.0"},
                      {"Feature": "2.0.0", "Core": "1.2.3"}):
            self.package("Feature.DI", "2.0.0", **edges)
            with self.subTest(edges=edges), self.assertRaises(release.ReleaseError):
                release.verify(plan, self.root, False)
        self.package("Feature.DI", "2.0.1", Feature="2.0.0")
        with self.assertRaises(release.ReleaseError):
            release.verify(plan, self.root, False)

    def test_only_hosted_registrations_must_declare_hosting_abstractions_in_the_package(self):
        registration = PREFIX + "Inbox.Extensions.Microsoft.DependencyInjection"
        provider = PREFIX + "Inbox.SqlServer"
        abstractions = "Microsoft.Extensions.Hosting.Abstractions"
        smoke_packages.check_declared_hosting(registration, {PREFIX + "Inbox", abstractions})
        smoke_packages.check_declared_hosting(provider, {registration})
        for package, dependencies in ((registration, {PREFIX + "Inbox"}),
                                      (registration, {abstractions, "Microsoft.Extensions.Hosting"}),
                                      (provider, {registration, abstractions})):
            with self.subTest(package=package, dependencies=dependencies), self.assertRaises(release.ReleaseError):
                smoke_packages.check_declared_hosting(package, dependencies)

    def test_broker_runtime_requires_its_own_client_and_no_host_irrespective_of_consumer_name(self):
        self.project("Core", "core")
        self.project("RabbitMq", "rabbitmq", "Core")
        projects = release.read_projects()
        versions = {name: "1.0.0" for name in projects}
        packages = [name + "/1.0.0" for name in projects]

        def verify(extras):
            smoke_packages.check_consumer("BrokerOnly", [PREFIX + "RabbitMq"], set(),
                                          packages + extras, projects, versions)

        client = "RabbitMQ.Client/7.0.0"
        verify([client])
        for extras in ([], [client, "Azure.Messaging.ServiceBus/7.0.0"],
                       [client, "Microsoft.Extensions.Hosting.Abstractions/10.0.0"]):
            with self.subTest(extras=extras), self.assertRaises(release.ReleaseError):
                verify(extras)

    def test_clean_consumer_must_restore_exact_versions_and_no_spurious_drivers(self):
        self.project("Core", "core")
        self.project("Feature", "feature", "Core")
        projects = release.read_projects()
        versions = {PREFIX + "Core": "1.0.0", PREFIX + "Feature": "2.0.0"}
        clean = [PREFIX + "Core/1.0.0", PREFIX + "Feature/2.0.0"]

        def verify(libraries):
            smoke_packages.check_consumer("Example", [PREFIX + "Feature"], set(), libraries, projects, versions)

        verify(clean)
        for incorrect in (clean[1:], clean + ["Npgsql/8.0.0"], [PREFIX + "Core/1.1.0", clean[1]]):
            with self.subTest(incorrect=incorrect), self.assertRaises(release.ReleaseError):
                verify(incorrect)


if __name__ == "__main__":
    unittest.main()
