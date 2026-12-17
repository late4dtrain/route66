"""Pack every component locally and compile clean consumers. Run after restoring the solution."""

import json
import subprocess
import tempfile
import zipfile
from pathlib import Path
from xml.etree import ElementTree as ET

import release


DRIVERS = {
    "SqlServer": "Microsoft.Data.SqlClient",
    "PostgreSql": "Npgsql",
    "MongoDb": "MongoDB.Driver",
    "AzureTableStorage": "Azure.Data.Tables",
}
FEATURES = ("Inbox", "Outbox", "Sagas")


def check_contents(feed, project, version):
    stem = project.name + "." + version
    with zipfile.ZipFile(feed / (stem + ".nupkg")) as package:
        if not package.read("README.md").strip() or f"lib/netstandard2.1/{project.name}.dll" not in package.namelist():
            raise release.ReleaseError(f"Missing README or .NET Standard assembly in {stem}.")
        metadata = ET.fromstring(package.read(project.name + ".nuspec")).find("{*}metadata")
        if metadata.findtext("{*}readme") != "README.md" or not metadata.findtext("{*}tags"):
            raise release.ReleaseError(f"Missing package metadata in {stem}.")
    with zipfile.ZipFile(feed / (stem + ".snupkg")) as symbols:
        if f"lib/netstandard2.1/{project.name}.pdb" not in symbols.namelist():
            raise release.ReleaseError(f"Missing symbols for {stem}.")


def consumers(projects):
    # The DI package is the entry point when a feature has separate runtime and registration packages.
    memory = []
    for feature in FEATURES:
        packages = [p for p in projects.values() if p.component == feature.lower()]
        [entry] = {p.name for p in packages} - {ref for p in packages for ref in p.references}
        memory.append(entry)
        yield feature, [entry], set()
    yield "Combined", memory, set()
    for project in projects.values():
        provider = project.name.split(".")[-1]
        if provider in DRIVERS:
            yield project.name.removeprefix(release.PREFIX), [project.name], {DRIVERS[provider]}


def write_consumer(directory, references, versions):
    directory.mkdir()
    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    ET.SubElement(ET.SubElement(project, "PropertyGroup"), "TargetFramework").text = "net10.0"
    items = ET.SubElement(project, "ItemGroup")
    for name in references:
        ET.SubElement(items, "PackageReference", Include=name, Version=f"[{versions[name]}]")
    ET.ElementTree(project).write(directory / f"{directory.name}.csproj")
    code = """
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Abstractions.Messages;
public record Accept : ICommand;
public record Dispatch : ICommand;
public static class Consumer
{
    public static void Configure(Route66Builder routes)
    {
"""
    if directory.name == "Combined":
        code += """
        routes.UseInbox(options => { options.For<Accept>(); options.UseInMemoryStore(); });
        routes.UseOutbox(options => { options.For<Dispatch>(); options.UseInMemoryStore(); });
        routes.UseSagas(options => options.UseInMemoryStore());
"""
    elif directory.name in FEATURES:
        code += f"        routes.Use{directory.name}(options => options.UseInMemoryStore());\n"
    else:
        feature, provider = directory.name.split(".")
        configure = '' if feature == 'Sagas' else 'store => store.ReservationDomain = "orders"'
        code += f"        routes.Use{feature}(options => options.Use{provider}Store({configure}));\n"
    code += "    }\n}\n"
    if directory.name == "Inbox":
        code += """
public sealed class CustomStore : IInboxStore, IInboxReceiptLookup, IReservationDomain
{
    private readonly InMemoryInboxStore store = new();
    public object ReservationDomain => DeliveryReservation.DomainFor(store);
    public Task InitializeAsync(CancellationToken token) => store.InitializeAsync(token);
    public Task<IInboxTransaction?> BeginAsync(string owner, string id, CancellationToken token) =>
        store.BeginAsync(owner, id, token);
    public Task<bool> IsCommittedAsync(string owner, string id, CancellationToken token) =>
        store.IsCommittedAsync(owner, id, token);
    public Task<int> PurgeAsync(string owner, TimeSpan retention, int count, CancellationToken token) =>
        store.PurgeAsync(owner, retention, count, token);
}

public interface ICustomSession { string Id { get; } }
public sealed class SessionProxy(IInboxSessionAccessor accessor) : ICustomSession
{
    public string Id => accessor.GetRequired<ICustomSession>().Id;
}

public sealed class Policy : IHandlerExecutionPolicy
{
    public ValueTask<ProbeResult> ProbeAsync(DeliveryInfo delivery, ProbePurpose purpose, CancellationToken token)
        => new(ProbeResult.Unknown);
    public async Task<ExecutionOutcome> ExecuteAsync<T>(HandlerAttempt<T> attempt, CancellationToken token)
        where T : IMessage
    {
        await attempt.InvokeAsync(token);
        return ExecutionOutcome.Handled;
    }
}

public sealed class Recovery : IDuplicateRecovery<Dispatch>
{
    public Task RecoverAsync(DeliveryInfo delivery, CancellationToken token) => Task.CompletedTask;
}

public static class Extension
{
    public static void Register(Route66Builder routes)
    {
        routes.AddExecutionPolicy<Policy>(new[] { typeof(Dispatch) });
        routes.AddDuplicateRecovery<Dispatch, Recovery>();
        routes.UseInbox(options =>
        {
            options.For<Accept>();
            options.UseStore<CustomStore>();
            options.AddSession<ICustomSession, SessionProxy>();
        });
    }
}
"""
        code = """#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Execution;
""" + code
    (directory / "Consumer.cs").write_text(code, encoding="utf-8")


def check_consumer(name, references, drivers, libraries, projects, versions):
    actual = {entry.split("/")[0] for entry in libraries}
    found = set(DRIVERS.values()) & actual
    if found != drivers:
        raise release.ReleaseError(f"{name} expected drivers {sorted(drivers)}, found {sorted(found)}.")

    # Resolve exactly the expected transitive packages at the synthetic versions. Sibling
    # providers must never appear, even through a mistakenly added project reference.
    expected = set()
    pending = list(references)
    while pending:
        package = pending.pop()
        if package not in expected:
            pending.extend(projects[package].references)
            expected.add(package)
    installed = {entry for entry in libraries if entry.startswith(release.PREFIX)}
    if installed != {f"{pkg}/{versions[pkg]}" for pkg in expected}:
        raise release.ReleaseError(f"Unexpected Route66 packages in {name}: {sorted(installed)}.")
    providers = {pkg for pkg in expected if pkg.split(".")[-1] in DRIVERS}
    if providers - set(references):
        raise release.ReleaseError(f"Unexpected sibling providers in {name}: {sorted(providers)}.")


def smoke_test(root):
    projects = release.read_projects()
    components = sorted({project.component for project in projects.values()})
    planned = {component: f"1.{i}.0-smoke" for i, component in enumerate(components, 1)}
    versions = {project.name: planned[project.component] for project in projects.values()}
    feed = root / "feed"
    # Use the existing NuGet cache as a read-only local feed for third-party packages.
    cache = subprocess.check_output(
        ["dotnet", "nuget", "locals", "global-packages", "--list", "--force-english-output"], text=True)
    cache = Path(cache.strip().split(": ", 1)[1])
    libraries = ET.Element("Solution")
    for project in projects.values():
        ET.SubElement(libraries, "Project", Path=project.path.as_posix())
    ET.ElementTree(libraries).write(root / "Libraries.slnx")
    subprocess.run(["dotnet", "pack", root / "Libraries.slnx", "--configuration", "Release",
                    "--artifacts-path", root / "artifacts", "--verbosity", "quiet",
                    f"-p:PackageOutputPath={feed}", f"-p:RestoreSources={cache}",
                    "-p:Route66Versions=" + " ".join(f"{name}={version}" for name, version in planned.items())],
                   check=True)
    release.verify_packages(feed, projects, planned, set(projects), online=False)
    for project in projects.values():
        check_contents(feed, project, versions[project.name])

    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    mapping = ET.SubElement(config, "packageSourceMapping")
    for key, path, pattern in (("local", feed, release.PREFIX + "*"), ("thirdparty", cache, "*")):
        ET.SubElement(sources, "add", key=key, value=str(path))
        ET.SubElement(ET.SubElement(mapping, "packageSource", key=key), "package", pattern=pattern)
    ET.ElementTree(config).write(root / "NuGet.Config")

    solution = ET.Element("Solution")
    cases = list(consumers(projects))
    for name, references, _ in cases:
        write_consumer(root / name, references, versions)
        ET.SubElement(solution, "Project", Path=f"{name}/{name}.csproj")
    ET.ElementTree(solution).write(root / "Consumers.slnx")
    subprocess.run(["dotnet", "build", "Consumers.slnx", "--configuration", "Release",
                    f"-p:RestorePackagesPath={root / 'packages'}", f"-p:RestoreConfigFile={root / 'NuGet.Config'}"],
                   cwd=root, check=True)
    for name, references, drivers in cases:
        assets = json.loads((root / name / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
        check_consumer(name, references, drivers, assets["libraries"], projects, versions)
    print(f"Checked {len(projects)} packages, {len(components)} component versions and {len(cases)} consumers.")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(prefix="route66-pack-") as directory:
        smoke_test(Path(directory))
