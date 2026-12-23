"""Pack all libraries at one prerelease version, compile clean consumers and run Direct after restoring the solution."""

import argparse
import json
import re
import subprocess
import tempfile
import zipfile
from pathlib import Path
from xml.etree import ElementTree as ET

import release
import dependency_audit


SMOKE_VERSION = "1.0.0-smoke"
DRIVERS = {
    "SqlServer": "Microsoft.Data.SqlClient",
    "PostgreSql": "Npgsql",
    "MongoDb": "MongoDB.Driver",
    "AzureTableStorage": "Azure.Data.Tables",
}
FEATURES = ("Inbox", "Outbox", "Sagas", "Recovery")
FEATURE_DI = {feature: release.PREFIX + feature + ".Extensions.Microsoft.DependencyInjection" for feature in FEATURES}
RECOVERY = release.PREFIX + "Recovery"
RECOVERY_BROKER = release.PREFIX + "RabbitMq.Extensions.Microsoft.DependencyInjection"
SESSION_BROKER = release.PREFIX + "AzureServiceBus.Extensions.Microsoft.DependencyInjection"
EF_ADAPTER = release.PREFIX + "Outbox.EntityFrameworkCore"
OPERATIONS = release.PREFIX + "Operations"
OPERATIONS_DI = OPERATIONS + ".Extensions.Microsoft.DependencyInjection"
WEB = OPERATIONS + ".AspNetCore"
# The combined samples do not exercise these packages in isolation. Each value
# names a public type a standalone consumer must be able to compile against.
STANDALONE_APIS = {
    "Core": "Abstractions.Messages.IMessage",
    "Extensions.Microsoft.DependencyInjection": "DependencyInjection.Route66Builder",
    "Serialization.SystemTextJson": "Serialization.SystemTextJson.SystemTextJsonMessageSerializer",
    "Direct": "Direct.DirectCommandTransport",
    "RabbitMq": "RabbitMq.RabbitMqReceiveLoop",
    "AzureServiceBus": "AzureServiceBus.ServiceBusReceiveLoop",
    "Inbox": "Inbox.IInboxStore",
    "Outbox": "Outbox.IOutboxStore",
    "Sagas": "Sagas.ISagaStateStore",
    "Operations.Extensions.Microsoft.DependencyInjection": "DependencyInjection.OperationsRegistration",
    "Operations.Recovery": "Operations.Recovery.RecoveryManagementEndpoint",
}
EF_PROVIDERS = {
    "SqlServer": ("Microsoft.EntityFrameworkCore.SqlServer", "UseSqlServer"),
    "PostgreSql": ("Npgsql.EntityFrameworkCore.PostgreSQL", "UseNpgsql"),
}
DIRECT_DI = release.PREFIX + "Direct.Extensions.Microsoft.DependencyInjection"
TABLES = release.PREFIX + "Sagas.AzureTableStorage"
JSON_MINIMUM = "10.0.16"
DIRECT_PACKAGES = {
    DIRECT_DI, release.PREFIX + "Direct", release.PREFIX + "Core",
    release.PREFIX + "Extensions.Microsoft.DependencyInjection",
}
BROKER_CLIENTS = {
    release.PREFIX + "RabbitMq": "RabbitMQ.Client",
    release.PREFIX + "AzureServiceBus": "Azure.Messaging.ServiceBus",
}
HOSTING_ABSTRACTIONS = "Microsoft.Extensions.Hosting.Abstractions"
HOSTING = {"Microsoft.Extensions.Hosting", HOSTING_ABSTRACTIONS}
HOSTED_REGISTRATIONS = {RECOVERY_BROKER, SESSION_BROKER, OPERATIONS_DI, *FEATURE_DI.values()}
DIRECT_PROGRAM = """using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddSingleton<List<int>>();
services.AddRoute66(routes => routes.UseDirect(direct =>
{
    direct.Receive<Add>().WithHandler<Handlers>();
    direct.Receive<Added>().WithHandler<Handlers>();
    direct.Receive<GetTotal>().WithHandler<Handlers>();
}));

await using var provider = services.BuildServiceProvider(validateScopes: true);
var router = provider.GetRequiredService<IRoute66Router>();
try
{
    await provider.GetRequiredService<IBatchRouter>().SendBatchAsync(new[] { new BatchItem<Add>(new Add(1)) });
    throw new InvalidOperationException("Direct should reject batch dispatch.");
}
catch (NotSupportedException) { }
await router.SendAsync(new Add(42));
var total = await router.QueryAsync<GetTotal, int>(new GetTotal());
if (total != 42)
    throw new InvalidOperationException($"Direct expected a total of 42, got {total}.");
Console.WriteLine("Direct command, event and query passed.");

public record Add(int Amount) : ICommand;
public record Added(int Amount) : IEvent;
public record GetTotal : IQuery<int>;

// Existing custom transports can implement just the single-message contract.
public sealed class Custom : ICommandTransport
{
    public Task SendAsync<T>(T message, CancellationToken token) where T : ICommand => Task.CompletedTask;
    public Task<ScheduledMessage> ScheduleSendAsync<T>(T message, DateTimeOffset due, CancellationToken token)
        where T : ICommand => throw new NotSupportedException();
    public Task<bool> CancelScheduledSendAsync<T>(string id, CancellationToken token)
        where T : ICommand => throw new NotSupportedException();
}

public sealed class Handlers(List<int> amounts) : ICommandHandler<Add>, IEventHandler<Added>, IQueryHandler<GetTotal, int>
{
    public Task HandleAsync(IMessageContext<Add> context, CancellationToken token) =>
        context.PublishAsync(new Added(context.Message.Amount), token);

    public Task HandleAsync(IMessageContext<Added> context, CancellationToken token)
    {
        amounts.Add(context.Message.Amount);
        return Task.CompletedTask;
    }

    public Task<int> HandleAsync(IQueryContext<GetTotal> context, CancellationToken token) =>
        Task.FromResult(amounts.Sum());
}
"""


def check_declared_hosting(package, dependencies):
    # A consumer's framework or another package can supply a missing assembly.
    # Check ownership in the packed manifest before examining the restored graph.
    expected = {HOSTING_ABSTRACTIONS} if package in HOSTED_REGISTRATIONS else set()
    declared = dependencies & HOSTING
    if declared != expected:
        raise release.ReleaseError(f"{package} must declare hosting dependencies {sorted(expected)}, found {sorted(declared)}.")


def check_contents(feed, project, version):
    stem = project.name + "." + version
    framework = "net10.0" if project.name in (EF_ADAPTER, WEB) else "netstandard2.1"
    with zipfile.ZipFile(feed / (stem + ".nupkg")) as package:
        if not package.read("README.md").strip() or f"lib/{framework}/{project.name}.dll" not in package.namelist():
            raise release.ReleaseError(f"Missing README or {framework} assembly in {stem}.")
        metadata = ET.fromstring(package.read(project.name + ".nuspec")).find("{*}metadata")
        check_declared_hosting(project.name, {dep.get("id") for dep in metadata.findall(".//{*}dependency")})
        if project.name == TABLES:
            deps = metadata.findall(".//{*}dependency[@id='System.Text.Json']")
            if len(deps) != 1 or deps[0].get("version") != JSON_MINIMUM:
                raise release.ReleaseError(f"{stem} must declare System.Text.Json {JSON_MINIMUM} as a minimum.")
        if metadata.findtext("{*}readme") != "README.md" or not metadata.findtext("{*}tags"):
            raise release.ReleaseError(f"Missing package metadata in {stem}.")
        if metadata.findtext("{*}license[@type='expression']") != "MIT":
            raise release.ReleaseError(f"Expected the MIT licence expression in {stem}.")
        if "LICENSE" not in package.namelist() or package.read("LICENSE") != (release.REPOSITORY / "LICENSE").read_bytes():
            raise release.ReleaseError(f"Missing or incorrect LICENSE in {stem}.")
    with zipfile.ZipFile(feed / (stem + ".snupkg")) as symbols:
        if f"lib/{framework}/{project.name}.pdb" not in symbols.namelist():
            raise release.ReleaseError(f"Missing {framework} symbols for {stem}.")


def consumers(projects):
    for package in STANDALONE_APIS:
        yield "Standalone." + package, [release.PREFIX + package], set()
    yield "Direct", [DIRECT_DI], set()
    yield "Tables.Standard", [TABLES], {"Azure.Data.Tables"}
    yield "Tables.Combined", [TABLES, release.PREFIX + "Serialization.SystemTextJson",
                              release.PREFIX + "Outbox.Extensions.Microsoft.DependencyInjection"], {"Azure.Data.Tables"}
    for feature, registration in FEATURE_DI.items():
        yield feature, [registration], set()
    yield "Combined", list(FEATURE_DI.values()), set()
    yield "Recovery.Runtime", [RECOVERY], set()
    yield "Capacity.RabbitMq", [RECOVERY_BROKER], set()
    yield "Capacity.ServiceBus", [SESSION_BROKER], set()
    yield "Operations.Runtime", [OPERATIONS], set()
    yield "Operations.Web", [WEB], set()
    yield "Operations.Provider", [OPERATIONS_DI, release.PREFIX + "Outbox.PostgreSql"], {"Npgsql"}
    yield "Operations.Host", [OPERATIONS_DI, WEB, OPERATIONS + ".Recovery",
                              RECOVERY + ".PostgreSql", RECOVERY_BROKER], {"Npgsql"}
    for name, broker, provider in (("RabbitMq", RECOVERY_BROKER, "PostgreSql"), ("ServiceBus", SESSION_BROKER, "SqlServer")):
        yield "Events." + name, [broker, RECOVERY + "." + provider], {DRIVERS[provider]}
    yield "Recovery.RabbitMq", [RECOVERY_BROKER, *(
        release.PREFIX + feature + ".PostgreSql" for feature in FEATURES
    )], {DRIVERS["PostgreSql"]}
    yield "EF", [EF_ADAPTER], set()
    for provider in EF_PROVIDERS:
        yield "EF." + provider, [EF_ADAPTER, release.PREFIX + "Outbox." + provider], {DRIVERS[provider]}
    for project in projects.values():
        provider = project.name.split(".")[-1]
        if provider in DRIVERS:
            yield project.name.removeprefix(release.PREFIX), [project.name], {DRIVERS[provider]}


def use_test_dependency(items, tests, name):
    # Keep the smoke consumers on versions already restored by the test projects.
    reference = ET.parse(release.SOURCE / tests / f"{tests}.csproj").find(
        f'.//PackageReference[@Include="{name}"]')
    if reference is None or not reference.get("Version"):
        raise release.ReleaseError(f"Missing {name} version in {tests}.")
    ET.SubElement(items, "PackageReference", Include=name, Version=reference.attrib["Version"])


def write_consumer(directory, references, version):
    directory.mkdir()
    project = ET.Element("Project", Sdk="Microsoft.NET.Sdk")
    properties = ET.SubElement(project, "PropertyGroup")
    standalone = directory.name.startswith("Standalone.")
    framework = "netstandard2.1" if standalone or directory.name == "Tables.Standard" else "net10.0"
    ET.SubElement(properties, "TargetFramework").text = framework
    ET.SubElement(properties, "WarningsAsErrors").text = "$(WarningsAsErrors);NU1605;NU1608"
    items = ET.SubElement(project, "ItemGroup")
    for name in references:
        ET.SubElement(items, "PackageReference", Include=name, Version=f"[{version}]")
    if standalone:
        api = STANDALONE_APIS[directory.name.removeprefix("Standalone.")]
        (directory / "Consumer.cs").write_text(
            f"public static class Consumer {{ public static System.Type Api => typeof({release.PREFIX}{api}); }}\n",
            encoding="utf-8")
    elif directory.name in ("Tables.Standard", "Tables.Combined", "Sagas.AzureTableStorage"):
        write_tables_consumer(directory, properties)
    elif directory.name == "Direct":
        ET.SubElement(properties, "OutputType").text = "Exe"
        ET.SubElement(properties, "ImplicitUsings").text = "enable"
        use_test_dependency(items, release.PREFIX + "Direct.Tests", "Microsoft.Extensions.DependencyInjection")
        (directory / "Program.cs").write_text(DIRECT_PROGRAM, encoding="utf-8")
    elif directory.name.startswith("Capacity."):
        write_capacity_consumer(directory)
    elif directory.name.startswith("Operations."):
        write_operations_consumer(directory)
    elif directory.name.startswith("Events."):
        write_event_consumer(directory)
    elif EF_ADAPTER in references:
        write_ef_consumer(directory, items)
    elif directory.name == "Recovery" or directory.name.startswith("Recovery."):
        write_recovery_consumer(directory)
    else:
        write_feature_consumer(directory)
    ET.ElementTree(project).write(directory / f"{directory.name}.csproj")


def write_tables_consumer(directory, properties):
    extra = ""
    if directory.name == "Tables.Combined":
        extra = """
        routes.UseOutbox(options => options.UseInMemoryStore());
        _ = new Late4dTrain.Route66.Serialization.SystemTextJson.SystemTextJsonMessageSerializer();
"""
    if directory.name == "Sagas.AzureTableStorage":
        ET.SubElement(properties, "OutputType").text = "Exe"
        (directory / "Program.cs").write_text("""
using System;
using System.Reflection;
using System.Text.Json;
var assembly = typeof(JsonDocument).Assembly;
var product = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
Console.WriteLine(JsonSerializer.Serialize(new {
    assembly = assembly.GetName().Name,
    identity = assembly.GetName().Version!.ToString(),
    product = product.Split('+')[0],
    runtime = Environment.Version.ToString()
}));
""", encoding="utf-8")
    (directory / "Consumer.cs").write_text("""
using Late4dTrain.Route66.DependencyInjection;
public static class Consumer
{
    public static void Configure(Route66Builder routes)
    {
        routes.UseSagas(options => options.UseAzureTableStorageStore());
""" + extra + """
    }

    public static void ConfigureIdentity(Route66Builder routes, System.Uri endpoint, Azure.Core.TokenCredential credential) =>
        routes.UseSagas(options => options.UseAzureTableStorageStore(endpoint, credential,
            settings => settings.TableName = "ConsumerSagas"));
}
""", encoding="utf-8")


def write_capacity_consumer(directory):
    rabbit = directory.name == "Capacity.RabbitMq"
    method = "UseRabbitMq" if rabbit else "UseAzureServiceBus"
    pool = "options.PublisherPool.Size = 4;" if rabbit else ""
    code = f"""
using System.Collections.Generic;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Batching;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.DependencyInjection;
public record Order(int Quantity) : ICommand;
public static class Consumer
{{
    public static void Configure(Route66Builder routes, string broker)
    {{
        routes.{method}(broker, options =>
        {{
            options.Capacity = new BrokerCapacityOptions {{ MaxInFlight = 8 }};
            options.StrictReplies = new() {{ Queues = new[] {{ "answers" }} }};
            options.QueryLimits = new Late4dTrain.Route66.Querying.BrokerQueryOptions
            {{
                MaxPending = 12,
                TotalTimeout = System.TimeSpan.FromSeconds(45),
                ShutdownTimeout = System.TimeSpan.FromSeconds(10)
            }};
            options.PrefetchCount = 8;
            {pool}
            options.Send<Order>().To("orders");
        }});
    }}
    public static Task<IReadOnlyList<BatchOutcome>> Send(IBatchRouter router, BatchItem<Order>[] orders) =>
        router.SendBatchAsync(orders, new BatchLimits(50, 131072));
}}
"""
    (directory / "Consumer.cs").write_text(code, encoding="utf-8")


def write_operations_consumer(directory):
    code = "using Late4dTrain.Route66.Operations;\n"
    if directory.name == "Operations.Runtime":
        code += """
public static class Consumer
{
    public static Observation Status(IOperationsMonitor monitor) => monitor.Get("board");
}
"""
    elif directory.name == "Operations.Web":
        code += """
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
public static class Consumer
{
    public static void Inspect(IEndpointRouteBuilder app) => app.MapRoute66Management("operators");
}
"""
    else:
        code += """
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using System;
"""
        if directory.name == "Operations.Host":
            code += """
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Late4dTrain.Route66.Operations.Recovery;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Abstractions.Messages;
public sealed record Placed(int Quantity) : IEvent;
public static class Consumer
{
    public static void Register(IServiceCollection services, string broker, string database)
    {
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseRabbitMq(broker, options => options.Receive<Placed>().Endpoint("board").DurableRetry("board").From("orders"));
            routes.UseRecovery(options => options.UsePostgreSqlStore(database));
        });
        services.AddRoute66Operations("orders", o =>
        {
            o.ReceiveFailureThreshold = 3;
            o.ReceiveFailureDuration = TimeSpan.FromSeconds(30);
            o.Receiver("board", "board");
            o.Worker("retries", "recovery");
        });
        services.AddSingleton<IManagedEndpoint>(sp =>
            new RecoveryManagementEndpoint("orders", "board", sp.GetRequiredService<RecoveryDispatcher>(), "board"));
        services.AddSingleton(sp => new Route66Management(sp.GetServices<IManagedEndpoint>(),
            (_, _, _, _, _) => default, sp.GetRequiredService<IOperationsMonitor>()));
    }
    public static void Map(IEndpointRouteBuilder app) => app.MapRoute66Management("operators");
}
"""
        else:
            code += """
public static class Consumer
{
    public static void Register(IServiceCollection services, string database)
    {
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:orders");
            routes.UseOutbox(options => options.UsePostgreSqlStore(database));
        });
        services.AddRoute66Operations("orders", o => o.Work("outgoing", "outbox"));
    }
}
"""
    (directory / "Consumer.cs").write_text(code, encoding="utf-8")


def write_ef_consumer(directory, items):
    code = """
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Outbox.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

public record OrderPlaced : IEvent;

public static class Orders
{
    public static Task<ProducerResult> Stage(IProducerOutbox producer, DbContext db,
        string key, string fingerprint, CancellationToken token) =>
        producer.StageAsync(db, key, fingerprint, async (writer, ct) =>
        {
            await db.SaveChangesAsync(ct);
            await writer.PublishAsync(new OrderPlaced(), ct);
        }, token);
"""
    if directory.name != "EF":
        provider = directory.name.split(".")[1]
        package, configure = EF_PROVIDERS[provider]
        use_test_dependency(items, EF_ADAPTER + ".Tests", package)
        code = "using Late4dTrain.Route66.DependencyInjection;\n" + code
        code += f"""
    public static void Configure(Route66Builder routes, DbContextOptionsBuilder db, string connection)
    {{
        db.{configure}(connection);
        routes.Source = new System.Uri("urn:route66:orders");
        routes.UseOutbox(options =>
        {{
            options.ProducerOnly = true;
            options.Use{provider}Store(connection);
        }});
    }}
"""
    (directory / "Consumer.cs").write_text(code + "}\n", encoding="utf-8")


def write_event_consumer(directory):
    code = """
using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Messaging;

public record Ready(int Quantity) : IEvent;

public sealed class Board : IEventHandler<Ready>, IEventObserver<Ready>
{
    public Task BeforeAsync(IMessageContext<Ready> context, CancellationToken token) => Task.CompletedTask;
    public Task HandleAsync(IMessageContext<Ready> context, CancellationToken token)
    {
        MessageMetadata metadata = ((IMessageMetadataContext)context).Metadata;
        return Task.CompletedTask;
    }
    public static void Configure(Route66Builder routes, string broker, string database)
    {
        routes.Source = new Uri("urn:board");
        routes.EventContract<Ready>("board", c =>
        {
            c.Alias("ready.v1");
            c.Subject("orders");
            c.Extension("tenant", propagate: true);
            c.StrictIdentity = true;
            c.Validate(e => e.Quantity > 0);
        });
        routes.ObserveEvent<Ready, Board>("board");
        routes.UseRecoverability<Ready>("board", p => p.MaxRetries = 1);
"""
    if directory.name == "Events.ServiceBus":
        code += """
        routes.UseRecovery(o => o.UseSqlServerStore(database));
        routes.UseAzureServiceBus(broker, bus =>
        {
            bus.Publish<Ready>().UseSessions().To("orders");
            bus.Receive<Ready>().Endpoint("board").UseSessions().WithHandler<Board>()
                .RequireHandler().DurableRetry("board").From("orders", "board");
        });
"""
    else:
        code += """
        routes.UseRecovery(o => o.UsePostgreSqlStore(database));
        routes.UseRabbitMq(broker, bus => bus.Receive<Ready>().Endpoint("board")
            .WithHandler<Board>(_ => new Board()).RequireHandler().DurableRetry("board").From("board"));
"""
    (directory / "Consumer.cs").write_text(code + "    }\n}\n", encoding="utf-8")


def write_recovery_consumer(directory):
    code = """
using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Recovery;
"""
    if directory.name != "Recovery.Runtime":
        code += "using Late4dTrain.Route66.DependencyInjection;\n"
    if directory.name == "Recovery.RabbitMq":
        code += """
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.Sagas;

public record Placed(Guid Id) : IEvent;
public record Paid(Guid Id) : IEvent;
public sealed class Projection : IEventHandler<Placed>, IEventHandler<Paid>
{
    public Task HandleAsync(IMessageContext<Placed> context, CancellationToken token) => Task.CompletedTask;
    public Task HandleAsync(IMessageContext<Paid> context, CancellationToken token) => Task.CompletedTask;
}
public sealed class State { }
public sealed class Workflow : IStartSagaHandler<State, Placed>, IContinueSagaHandler<State, Paid>
{
    public Task HandleAsync(ISagaContext<State, Placed> context, CancellationToken token) => Task.CompletedTask;
    public Task HandleAsync(ISagaContext<State, Paid> context, CancellationToken token) => Task.CompletedTask;
}
"""
    code += """
public static class Consumer
{
    public static Task<int> Drain(RecoveryDispatcher worker, CancellationToken token) => worker.DrainAsync(token);
    public static Task<RecoveryQuarantinePage> Inspect(RecoveryDispatcher worker, string endpoint,
        string after, CancellationToken token) => worker.ListQuarantinePageAsync(endpoint, after, 25, token);
    public static Task<RecoveryAudit> Resume(RecoveryDispatcher worker, RecoverySummary item,
        string operationId, CancellationToken token) =>
        worker.ResumeAsync(item.Key, item.Revision, operationId, "Destination repaired", token);
"""
    if directory.name == "Recovery.Runtime":
        code += """
    public static IRecoveryStore TestStore() => new InMemoryRecoveryStore();
    public static IRecoveryEndpointQuery TestIndex() => new InMemoryRecoveryStore();
"""
    elif directory.name == "Recovery.RabbitMq":
        code += """
    public static void Configure(Route66Builder routes, string broker, string database)
    {
        routes.Source = new Uri("urn:orders");
        routes.UseRecovery(options => options.UsePostgreSqlStore(database));
        routes.UseRabbitMq(broker, rabbit =>
        {
            rabbit.Receive<Placed>().Endpoint("orders").WithHandler<Projection>().RequireHandler()
                .DurableRetry("orders", "orders.dead").From("orders");
            rabbit.Receive<Paid>().Endpoint("orders").WithHandler<Projection>().RequireHandler()
                .DurableRetry("orders", "orders.dead").From("orders");
        });
        routes.UseInbox(options =>
        {
            options.Cleanup = new CleanupOptions { PageSize = 100 };
            options.For<Placed>("orders");
            options.UsePostgreSqlStore(database);
        });
        routes.UseOutbox(options =>
        {
            options.Cleanup = new CleanupOptions { MaxPages = 5 };
            options.For<Paid>("orders");
            options.MapSavedEvent<Paid>("paid.v1");
            options.MaxDeliveryAttempts = 3;
            options.DeliveryTimeout = TimeSpan.FromMinutes(3);
            options.UsePostgreSqlStore(database);
        });
        routes.UseSagas(options =>
        {
            options.UsePostgreSqlStore(database);
            options.ReadLimits = new SagaReadLimits(pageSize: 25, maxPages: 2, maxRecords: 50);
            options.DeadlinePolicy = new SagaDeadlinePolicy(3, TimeSpan.FromSeconds(30),
                TimeSpan.FromDays(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
            options.Add<Workflow, State>().Named("workflow").Endpoint("orders")
                .StartsWith<Placed>(m => m.Id).ContinuesWith<Paid>(m => m.Id)
                .WhenMissing(SagaMissingState.Defer).RetainCompletion(TimeSpan.FromDays(1));
        });
    }

    public static Task<bool> ResumeOutgoing(OutboxRecovery recovery, OutboxFailure item,
        Guid operationId, CancellationToken token) =>
        recovery.ResumeAsync(item.Id, item.Revision, operationId, "Destination repaired", token);

    public static Task<SagaDeadlinePage> InspectTimers(SagaRecoveryOperations recovery, CancellationToken token) =>
        recovery.ListDeadlinePageAsync("workflow", pageSize: 10, quarantinedOnly: true, token: token);

    public static Task<SagaDeadlineResume> ResumeDeadline(SagaRecoveryOperations recovery, string key,
        SagaDeadlineSummary item, string operation, string actor, CancellationToken token) =>
        recovery.ResumeDeadlineAsync("workflow", key, item.InstanceId, item.Name, item.Generation,
            item.Revision, operation, actor, "Mapping restored", token);
"""
    else:
        provider = directory.name.partition(".")[2]
        if provider == "MongoDb":
            argument = ", MongoDB.Driver.IMongoDatabase database"
        else:
            argument = ", string database" if provider else ""
        select = f"Use{provider}Store(database)" if provider else "UseInMemoryStoreForTests()"
        code += f"""
    public static void Configure(Route66Builder routes{argument})
    {{
        routes.Source = new Uri("urn:orders");
        routes.UseRecovery(options =>
        {{
            options.Policy.MaxAttempts = 2;
            options.{select};
        }});
    }}
"""
        if provider == "SqlServer":
            code += """
    public static void ConfigureIdentity(Route66Builder routes, Func<Microsoft.Data.SqlClient.SqlConnection> connect) =>
        routes.UseRecovery(options => options.UseSqlServerStore(connect, "consumer_recovery"));

    public static IRecoveryStore Store(Func<Microsoft.Data.SqlClient.SqlConnection> connect) =>
        new Late4dTrain.Route66.Recovery.SqlServer.SqlServerRecoveryStore(connect);
"""
    (directory / "Consumer.cs").write_text(code + "}\n", encoding="utf-8")


def write_feature_consumer(directory):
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
        routes.Source = new System.Uri("urn:combined");
        routes.UseRecovery(options => options.UseInMemoryStoreForTests());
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


def check_consumer(name, references, drivers, libraries, projects, version):
    actual = {entry.split("/")[0] for entry in libraries}
    found = set(DRIVERS.values()) & actual
    if found != drivers:
        raise release.ReleaseError(f"{name} expected drivers {sorted(drivers)}, found {sorted(found)}.")
    ef = {p for p in actual if p.startswith(("Microsoft.EntityFrameworkCore", "Npgsql.EntityFrameworkCore"))}
    if EF_ADAPTER not in references and ef:
        raise release.ReleaseError(f"{name} unexpectedly requires EF Core: {sorted(ef)}.")
    if EF_ADAPTER in references and "Microsoft.EntityFrameworkCore.Relational" not in ef:
        raise release.ReleaseError(f"Missing EF Core Relational in {name}.")
    brokers = actual & set(BROKER_CLIENTS.values())
    expected_brokers = {client for broker, client in BROKER_CLIENTS.items()
                        if broker in references or broker + ".Extensions.Microsoft.DependencyInjection" in references}
    if brokers != expected_brokers:
        raise release.ReleaseError(f"{name} expected broker clients {sorted(expected_brokers)}, found {sorted(brokers)}.")
    # Registration packages may bring hosting abstractions. No Route66 package
    # chooses a host for its consumer, including when a provider pulls in DI.
    allowed = {HOSTING_ABSTRACTIONS} if actual & HOSTED_REGISTRATIONS else set()
    unexpected = (actual & HOSTING) - allowed
    if unexpected:
        raise release.ReleaseError(f"{name} unexpectedly requires hosting: {sorted(unexpected)}.")
    if name == "Direct":
        # The project graph itself might have acquired an unwanted dependency.
        packages = {pkg for pkg in actual if pkg.startswith(release.PREFIX)}
        if packages != DIRECT_PACKAGES:
            raise release.ReleaseError(f"Unexpected Route66 packages in Direct: {sorted(packages)}.")

    # Resolve exactly the expected transitive packages at the shared version. Sibling
    # providers must never appear, even through a mistakenly added project reference.
    expected = set()
    pending = list(references)
    while pending:
        package = pending.pop()
        if package not in expected:
            pending.extend(projects[package].references)
            expected.add(package)
    installed = {entry for entry in libraries if entry.startswith(release.PREFIX)}
    if installed != {f"{pkg}/{version}" for pkg in expected}:
        raise release.ReleaseError(f"Unexpected Route66 packages in {name}: {sorted(installed)}.")
    providers = {pkg for pkg in expected if pkg.split(".")[-1] in DRIVERS}
    if providers - set(references):
        raise release.ReleaseError(f"Unexpected sibling providers in {name}: {sorted(providers)}.")


def smoke_test(root, audit_report=None):
    projects = release.read_projects()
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
                    f"-p:PackageOutputPath={feed}", f"-p:RestoreSources={cache}", f"-p:Version={SMOKE_VERSION}"],
                   check=True)
    release.verify_packages(feed, projects, SMOKE_VERSION)
    for project in projects.values():
        check_contents(feed, project, SMOKE_VERSION)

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
        write_consumer(root / name, references, SMOKE_VERSION)
        ET.SubElement(solution, "Project", Path=f"{name}/{name}.csproj")
    ET.ElementTree(solution).write(root / "Consumers.slnx")
    subprocess.run(["dotnet", "build", "Consumers.slnx", "--configuration", "Release",
                    f"-p:RestorePackagesPath={root / 'packages'}", f"-p:RestoreConfigFile={root / 'NuGet.Config'}"],
                   cwd=root, check=True)
    for name, references, drivers in cases:
        assets = json.loads((root / name / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
        check_consumer(name, references, drivers, assets["libraries"], projects, SMOKE_VERSION)
        if TABLES in references:
            resolved = [lib.split("/")[1] for lib in assets["libraries"] if lib.startswith("System.Text.Json/")]
            if name == "Tables.Standard" and not resolved:
                raise release.ReleaseError("Missing System.Text.Json in the .NET Standard consumer.")
            for version in resolved:
                check_json_version(version)
            print(f"{name} JSON package: {resolved or 'supplied by the platform'}")
    subprocess.run(["dotnet", root / "Direct/bin/Release/net10.0/Direct.dll"], cwd=root, check=True)
    runtime = json.loads(subprocess.check_output(
        ["dotnet", "Sagas.AzureTableStorage/bin/Release/net10.0/Sagas.AzureTableStorage.dll"], cwd=root, text=True))
    check_json_version(runtime["product"])
    print("Loaded JSON assembly:", runtime)
    components = {project.component for project in projects.values()}
    print(f"Checked {len(projects)} packages, {len(components)} components and {len(cases)} consumers at {SMOKE_VERSION}.")
    if audit_report:
        dependency_audit.audit(audit_report, [release.SOURCE / "Route66.slnx", root / "Consumers.slnx"], runtime)


def check_json_version(value):
    # These are the two servicing lines covered by the provider checks.
    match = re.fullmatch(r"(10|11)\.0\.(\d+)", value)
    if not match or int(match[2]) < {"10": 16, "11": 1}[match[1]]:
        raise release.ReleaseError(f"Expected a patched System.Text.Json, got {value}.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--audit-report", type=Path, help="Also audit the solution and packed consumers using nuget.org")
    parser.add_argument("--pack-root", type=Path, help="Build in a new private directory for subsequent local drills")
    args = parser.parse_args()
    if args.audit_report:
        dependency_audit.initialize(args.audit_report)
    if args.pack_root:
        root = args.pack_root.resolve()
        root.mkdir(mode=0o700)
        smoke_test(root, args.audit_report)
    else:
        with tempfile.TemporaryDirectory(prefix="route66-pack-") as directory:
            smoke_test(Path(directory), args.audit_report)
