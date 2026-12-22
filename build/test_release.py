import io
import os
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
        self.src.mkdir()
        self.feed = self.root / "packages"
        self.feed.mkdir()
        (self.src / "Directory.Build.props").write_text(
            "<Project><PropertyGroup><TargetFramework>netstandard2.1</TargetFramework></PropertyGroup></Project>")
        self.enterContext(patch.multiple(release, REPOSITORY=self.root, SOURCE=self.src))

    def project(self, name, component, *references, items="", framework=None):
        path = self.src / (PREFIX + name) / (PREFIX + name + ".csproj")
        path.parent.mkdir(parents=True, exist_ok=True)
        refs = "".join(
            f"<ProjectReference Include='../{PREFIX}{ref}/{PREFIX}{ref}.csproj' />"
            for ref in references
        )
        path.write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
            <PropertyGroup>
                <Route66Component>{component}</Route66Component>
                {f'<TargetFramework>{framework}</TargetFramework>' if framework else ''}
                <PackageTags>tests</PackageTags>
                <Description>{name}</Description>
            </PropertyGroup>
            <ItemGroup>{refs}{items}</ItemGroup>
        </Project>""", encoding="utf-8-sig")
        return path

    def test_one_tag_selects_all_projects_in_dependency_order(self):
        self.project("Core", "core")
        self.project("Feature", "feature", "Core", items="<!-- <ProjectReference Include=\"Bad.csproj\"/> -->")
        self.project("Adapter", "feature", "Feature")
        self.project("Provider", "provider", "Adapter")
        self.project("Other", "other")
        for version in ("0.0.1", "1.0.0-pre", "1.0.0-pre.1", "1.0.0-beta.1", "1.2.3-0.rc-2.003x", "10.4.12"):
            with self.subTest(version=version):
                plan = release.plan("v" + version)
                self.assertEqual(version, plan["version"])
                ids = plan["package_ids"].split()
                self.assertCountEqual([PREFIX + name for name in ("Core", "Feature", "Adapter", "Provider", "Other")], ids)
                self.assertEqual([f"src/{name}/{name}.csproj" for name in ids], plan["projects"].split())
                for dependency, consumer in (("Core", "Feature"), ("Feature", "Adapter"), ("Adapter", "Provider")):
                    self.assertLess(ids.index(PREFIX + dependency), ids.index(PREFIX + consumer))
                self.assertEqual(plan, release.plan("v" + version))

    def test_cli_and_actions_outputs_match(self):
        self.project("Core", "core")
        self.project("Adapter", "adapter", "Core")
        output, summary = self.root / "outputs", self.root / "summary"
        self.enterContext(patch.dict(os.environ, {"GITHUB_OUTPUT": str(output), "GITHUB_STEP_SUMMARY": str(summary)}))
        self.enterContext(patch("sys.argv", ["release.py", "plan", "v1.0.0-beta.1"]))
        stdout = self.enterContext(patch("sys.stdout", new_callable=io.StringIO))
        self.assertEqual(0, release.main())
        self.assertEqual(output.read_text(encoding="utf-8"), stdout.getvalue())
        self.assertEqual([
            "version=1.0.0-beta.1",
            f"projects=src/{PREFIX}Core/{PREFIX}Core.csproj src/{PREFIX}Adapter/{PREFIX}Adapter.csproj",
            f"package_ids={PREFIX}Core {PREFIX}Adapter",
        ], stdout.getvalue().splitlines())
        self.assertIn("Route66 1.0.0-beta.1", summary.read_text(encoding="utf-8"))

    def test_invalid_tags_fail(self):
        self.project("Core", "core")
        for tag in ("core/v1.2.3", "1.2.3", "v01.2.3", "v1.02.3", "v1.2.03", "v1.0", "v1.0.0.0", "v1.0.0+build",
                    "v1.0.0-rc+build", "v1.0.0-rc.01", "v1.0.0-", "v1.0.0-rc..1", "v1.0.0-rc_2", "v1.0.0\n",
                    "v1.0.0-rc/2", "v1.0.0-rc.1\u0662"):
            with self.subTest(tag=tag), self.assertRaises(release.ReleaseError):
                release.plan(tag)

    def test_package_ids_must_be_safe_in_workflow_outputs(self):
        self.project("Unsafe Name", "feature")
        with self.assertRaisesRegex(release.ReleaseError, "must name"):
            release.plan("v1.0.0")

    def test_tag_version_must_fit_the_generated_assembly_version(self):
        self.assertEqual("65534.0.1-rc.65535", release.release_version("v65534.0.1-rc.65535"))
        for tag in ("v65535.0.0", "v1.65535.0", "v1.0.65535", "v20261222.0.0-beta.1"):
            with self.subTest(tag=tag), self.assertRaisesRegex(release.ReleaseError, "assembly version"):
                release.release_version(tag)

    def test_linked_globs_remain_available_for_architecture_checks(self):
        for name, separator in (("One", "/"), ("Two", "\\")):
            include = "../Shared/Relational/*.cs".replace("/", separator)
            self.project(name, name.lower(), items=f'<Compile Include="{include}" Link="Shared/%(Filename).cs" />')
        for project in release.read_projects().values():
            self.assertEqual((":(glob)src/Shared/Relational/*.cs",), project.linked_inputs)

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
            '<Compile Include="../../External/*.cs" />',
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

    def package(self, name, version, *, suffixes=(".nupkg", ".snupkg"), declared_id=None, declared_version=None,
                payload=True, include_metadata=True, framework="netstandard2.1", **dependencies):
        package_id = PREFIX + name
        edges = "".join(f'<dependency id="{PREFIX}{key}" version="{value}" />'
                        for key, value in dependencies.items())
        for suffix in suffixes:
            symbols = suffix == ".snupkg"
            metadata = ('<packageTypes><packageType name="SymbolsPackage"/></packageTypes>' if symbols
                        else '<license type="expression">MIT</license>')
            with zipfile.ZipFile(self.feed / f"{package_id}.{version}{suffix}", "w") as archive:
                archive.writestr("[Content_Types].xml", "")
                archive.writestr("_rels/.rels", "")
                archive.writestr("package/services/metadata/core-properties/nuget.psmdcp", "")
                if not symbols:
                    archive.writestr("LICENSE", "MIT")
                    archive.writestr("README.md", "Example")
                archive.writestr(f"{package_id}.nuspec", f"""<package xmlns="urn:nuget">
                    <metadata><id>{declared_id or package_id}</id><version>{declared_version or version}</version>
                    {metadata if include_metadata else ""}
                    <dependencies><group>{edges}<dependency id="Driver" version="4.0.0"/></group></dependencies>
                    </metadata></package>""")
                if payload is not False:
                    signature = b"BSJB" if symbols else b"MZ"
                    data = signature + b"fixture" if payload is True else payload
                    archive.writestr(f"lib/{framework}/{package_id}" + (".pdb" if symbols else ".dll"), data)

    def test_verification_requires_every_direct_dependency_at_the_tag_version(self):
        self.enterContext(patch("builtins.print"))
        self.project("Core", "core")
        self.project("Feature", "feature", "Core")
        self.project("Feature.DI", "feature", "Feature")
        projects = release.read_projects()
        version = "1.0.0-beta.1"
        self.package("Core", version)
        self.package("Feature", version, Core=version)
        self.package("Feature.DI", version, Feature=version)
        release.verify_packages(self.feed, projects, version)

        for target, edges in (
            ("Feature.DI", {}),
            ("Feature.DI", {"Feature": "1.0.0"}),
            ("Feature.DI", {"Feature": version, "Extra": version}),
            ("Feature.DI", {"Feature": version, "Core": version}),
            ("Feature", {"Core": "0.9.0"}),
            ("Feature", {"Core": f"[{version}]"}),
        ):
            self.package(target, version, **edges)
            with self.subTest(target=target, edges=edges), self.assertRaisesRegex(release.ReleaseError, "should depend"):
                release.verify_packages(self.feed, projects, version)
            dependency = "Feature" if target == "Feature.DI" else "Core"
            self.package(target, version, **{dependency: version})

    def test_missing_duplicate_or_unexpected_packages_and_symbols_fail(self):
        self.project("Core", "core")
        projects = release.read_projects()
        version = "1.2.3"
        for suffix in (".nupkg", ".snupkg"):
            self.package("Core", version)
            package = self.feed / f"{PREFIX}Core.{version}{suffix}"
            duplicate = self.feed / f"other{suffix}"
            duplicate.write_bytes(package.read_bytes())
            with self.subTest(duplicate=suffix), self.assertRaisesRegex(release.ReleaseError, "unexpected files"):
                release.verify_packages(self.feed, projects, version)
            duplicate.unlink()
            package.unlink()
            with self.subTest(missing=suffix), self.assertRaisesRegex(release.ReleaseError, "Missing packages"):
                release.verify_packages(self.feed, projects, version)
        self.package("Core", version)
        self.package("Core", "1.2.4")
        with self.assertRaisesRegex(release.ReleaseError, "unexpected files"):
            release.verify_packages(self.feed, projects, version)

    def test_release_artifact_rejects_side_files_and_nested_directories(self):
        self.project("Core", "core")
        self.package("Core", "1.0.0")
        projects = release.read_projects()
        extra = self.feed / "unrelated.log"
        extra.write_text("local only")
        with self.assertRaisesRegex(release.ReleaseError, "unexpected files"):
            release.verify_packages(self.feed, projects, "1.0.0")
        extra.unlink()
        (self.feed / "reports").mkdir()
        with self.assertRaisesRegex(release.ReleaseError, "regular package files"):
            release.verify_packages(self.feed, projects, "1.0.0")

    def test_unplanned_files_cannot_ship_in_packages_or_symbols(self):
        self.project("Core", "core")
        projects = release.read_projects()
        for suffix in (".nupkg", ".snupkg"):
            self.package("Core", "1.0.0")
            with zipfile.ZipFile(self.feed / f"{PREFIX}Core.1.0.0{suffix}", "a") as archive:
                archive.writestr("docs/local/private.md", "local only")
            with self.subTest(suffix=suffix), self.assertRaisesRegex(release.ReleaseError, "unexpected archive"):
                release.verify_packages(self.feed, projects, "1.0.0")

    def test_verification_checks_identity_metadata_and_payload_inside_both_archives(self):
        self.project("Core", "core")
        projects = release.read_projects()
        version = "1.2.3"
        for suffix in (".nupkg", ".snupkg"):
            self.package("Core", version)
            for options in ({"declared_id": PREFIX + "Other"}, {"declared_version": "1.2.4"},
                            {"payload": False}, {"payload": b""}, {"payload": b"invalid"}, {"framework": "net8.0"},
                            {"include_metadata": False}):
                self.package("Core", version, suffixes=(suffix,), **options)
                with self.subTest(suffix=suffix, options=options), self.assertRaises(release.ReleaseError):
                    release.verify_packages(self.feed, projects, version)
            (self.feed / f"{PREFIX}Core.{version}{suffix}").write_bytes(b"invalid archive")
            with self.subTest(corrupt=suffix), self.assertRaisesRegex(release.ReleaseError, "Cannot read"):
                release.verify_packages(self.feed, projects, version)

    def test_payload_crc_and_duplicate_entries_are_checked_with_a_framework_override(self):
        self.project("Adapter", "adapter", framework="net10.0")
        project = release.read_projects()[PREFIX + "Adapter"]
        for suffix, extension in ((".nupkg", "dll"), (".snupkg", "pdb")):
            self.package("Adapter", "1.0.0", framework="net10.0")
            package = self.feed / f"{project.name}.1.0.0{suffix}"
            release.verify_package(package, project, "1.0.0")
            original = package.read_bytes()
            package.write_bytes(original.replace(b"fixture", b"damaged"))
            with self.subTest(suffix=suffix), self.assertRaisesRegex(release.ReleaseError, "Cannot read"):
                release.verify_package(package, project, "1.0.0")
            package.write_bytes(original)
            with zipfile.ZipFile(package, "a") as archive, self.assertWarns(UserWarning):
                archive.writestr(f"lib/net10.0/{project.name}.{extension}", b"duplicate")
            with self.subTest(suffix=suffix), self.assertRaisesRegex(release.ReleaseError, "Duplicate archive"):
                release.verify_package(package, project, "1.0.0")

    def test_verify_command_uses_the_tag_as_the_only_version(self):
        self.enterContext(patch("builtins.print"))
        self.project("Core", "core")
        self.package("Core", "1.0.0")
        for tag, expected in (("v1.0.0", 0), ("v1.0.1", 1), ("core/v1.0.0", 1)):
            with self.subTest(tag=tag), patch("sys.argv", ["release.py", "verify", tag, str(self.feed)]):
                self.assertEqual(expected, release.main())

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
        packages = [name + "/1.0.0" for name in projects]

        def verify(extras):
            smoke_packages.check_consumer("BrokerOnly", [PREFIX + "RabbitMq"], set(),
                                          packages + extras, projects, "1.0.0")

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
        clean = [PREFIX + "Core/1.0.0", PREFIX + "Feature/1.0.0"]

        def verify(libraries):
            smoke_packages.check_consumer("Example", [PREFIX + "Feature"], set(), libraries, projects, "1.0.0")

        verify(clean)
        for incorrect in (clean[1:], clean + ["Npgsql/8.0.0"], [PREFIX + "Core/1.1.0", clean[1]]):
            with self.subTest(incorrect=incorrect), self.assertRaises(release.ReleaseError):
                verify(incorrect)


if __name__ == "__main__":
    unittest.main()
