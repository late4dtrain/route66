using System.Reflection;
using System.Text.RegularExpressions;
using Late4dTrain.Route66.AzureServiceBus;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Inbox;
using Late4dTrain.Route66.Direct;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.RabbitMq;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class LogEventFixture
{
    // Each package's event ID range; a package's dependency-injection assembly shares its range.
    private static readonly (string Package, int First, int Last, Assembly[] Assemblies)[] Packages =
    {
        ("core", 1000, 1999, new[] { typeof(HandlerRunner).Assembly }),
        ("direct", 2000, 2999, new[] { typeof(DirectScheduler).Assembly }),
        ("Azure Service Bus", 3000, 3999, new[] { typeof(ServiceBusReceiveLoop).Assembly, typeof(Route66AzureServiceBusBuilder).Assembly }),
        ("RabbitMQ", 4000, 4999, new[] { typeof(RabbitMqReceiveLoop).Assembly, typeof(Route66RabbitMqBuilder).Assembly }),
        ("sagas", 5000, 5999, new[] { typeof(ISagaStateStore).Assembly, typeof(Route66SagaOptions).Assembly }),
        ("outbox", 6000, 6999, new[] { typeof(OutboxDispatcher).Assembly }),
        ("inbox", 7000, 7999, new[] { typeof(InboxMaintenance).Assembly }),
        ("operations", 9000, 9999, new[] { typeof(OperationsRegistration).Assembly })
    };

    private List<LogEvent> _events = new();
    private string _readme = string.Empty;

    public void GivenTheLogEventsOfEveryRoute66Package()
    {
        _events = Packages
            .SelectMany(package => package.Assemblies.Select(assembly => (package, assembly)))
            .SelectMany(packageAssembly => packageAssembly.assembly.GetTypes()
                .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                .Select(method => (method, attribute: method.GetCustomAttribute<LoggerMessageAttribute>()))
                .Where(logMethod => logMethod.attribute is not null)
                .Select(logMethod => new LogEvent(
                    packageAssembly.package.Package,
                    packageAssembly.package.First,
                    packageAssembly.package.Last,
                    logMethod.attribute!.EventId,
                    logMethod.attribute.EventName ?? string.Empty,
                    logMethod.attribute.Level,
                    $"{logMethod.method.DeclaringType!.Name}.{logMethod.method.Name}")))
            .ToList();
    }

    public void GivenTheReadme()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !(File.Exists(Path.Combine(directory.FullName, "README.md")) && Directory.Exists(Path.Combine(directory.FullName, "src"))))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("the tests run from inside the repository");
        _readme = File.ReadAllText(Path.Combine(directory!.FullName, "README.md"));
    }

    public void ThenEveryPackageShouldHaveLogEvents()
    {
        _events.Select(logEvent => logEvent.Package).Distinct().ShouldBe(Packages.Select(package => package.Package), ignoreOrder: true);
    }

    public void ThenNoTwoEventsShouldShareAnId()
    {
        _events.GroupBy(logEvent => logEvent.Id).Where(sameId => sameId.Count() > 1)
            .Select(sameId => $"{sameId.Key}: {string.Join(", ", sameId.Select(logEvent => logEvent.Method))}")
            .ShouldBeEmpty();
    }

    public void ThenEveryEventIdShouldBeInItsPackagesRange()
    {
        _events.Where(logEvent => logEvent.Id < logEvent.First || logEvent.Id > logEvent.Last)
            .Select(logEvent => $"{logEvent.Method} has {logEvent.Id}, outside {logEvent.Package}'s {logEvent.First}–{logEvent.Last}")
            .ShouldBeEmpty();
    }

    public void ThenNoTwoEventsInAPackageShouldShareAName()
    {
        _events.GroupBy(logEvent => (logEvent.Package, logEvent.Name)).Where(sameName => sameName.Count() > 1)
            .Select(sameName => $"{sameName.Key.Package}: {sameName.Key.Name}")
            .ShouldBeEmpty();
        _events.ShouldNotContain(logEvent => logEvent.Name.Length == 0);
    }

    // Each event is a row "| <id> | `<name>` | <level> | …" in the README's Log events table, and every row is an event.
    public void ThenTheReadmeShouldListExactlyTheseEvents()
    {
        var documented = Regex.Matches(_readme, @"^\| (\d{4}) \| `(\w+)` \| (\w+) \|", RegexOptions.Multiline)
            .Select(row => (Id: int.Parse(row.Groups[1].Value), Name: row.Groups[2].Value, Level: row.Groups[3].Value))
            .ToList();

        documented.ShouldBe(_events.Select(logEvent => (logEvent.Id, logEvent.Name, Level: logEvent.Level.ToString())), ignoreOrder: true);
    }

    private sealed record LogEvent(string Package, int First, int Last, int Id, string Name, LogLevel Level, string Method);
}
