using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Operations;
using Late4dTrain.Route66.Outbox;
using Late4dTrain.Route66.RabbitMq;
using Late4dTrain.Route66.Recovery;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class MetricInstrumentFixture
{
    private readonly List<(string Name, string Type, string? Unit)> _instruments = new();
    private string _readme = string.Empty;

    public void GivenEveryInstrumentOnRoute66sMeter()
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes =>
        {
            routes.Source = new Uri("urn:metrics");
            routes.UseOutbox(options => options.UseInMemoryStore());
            routes.UseRecovery(options => options.UseInMemoryStoreForTests());
        });
        services.AddRoute66Operations("inventory");
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOperationsMonitor>();
        var metrics = provider.GetRequiredService<Route66Metrics>();
        using var meter = metrics.Meter;
        provider.GetRequiredService<OutboxDispatcher>();
        provider.GetRequiredService<RecoveryDispatcher>();

        // Feature-owned instruments are created on the same meter by internal types in their packages.
        typeof(RabbitMqConnection).Assembly.GetType("Late4dTrain.Route66.RabbitMq.RabbitMqPublisherMetrics", throwOnError: true)!
            .GetMethod("For")!
            .Invoke(null, new object[] { metrics });
        typeof(ISagaStateStore).Assembly.GetType("Late4dTrain.Route66.Sagas.SagaMetrics", throwOnError: true)!
            .GetMethod("For")!
            .Invoke(null, new object[] { metrics });

        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter == metrics.Meter)
                {
                    _instruments.Add((instrument.Name, instrument.GetType().Name.Split('`')[0], instrument.Unit));
                }
            }
        };
        listener.Start();
    }

    public void GivenTheReadme()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !(File.Exists(Path.Combine(directory.FullName, "README.md")) && Directory.Exists(Path.Combine(directory.FullName, "src"))))
        {
            directory = directory.Parent;
        }

        _readme = File.ReadAllText(Path.Combine(directory!.FullName, "README.md"));
    }

    // Each instrument is a row "| `<name>` | <Counter or Histogram> | `<unit>` | …" in the README's Metrics table, and every
    // such row is an instrument.
    public void ThenTheReadmeShouldListExactlyTheseInstruments()
    {
        var documented = Regex.Matches(_readme, @"^\| `([a-z0-9_.]+)` \| (Counter|UpDownCounter|Histogram|ObservableCounter|ObservableGauge) \| `([^`]+)` \|", RegexOptions.Multiline)
            .Select(row => (Name: row.Groups[1].Value, Type: row.Groups[2].Value, Unit: (string?)row.Groups[3].Value))
            .ToList();

        _instruments.ShouldNotBeEmpty();
        documented.ShouldBe(_instruments, ignoreOrder: true);
    }
}
