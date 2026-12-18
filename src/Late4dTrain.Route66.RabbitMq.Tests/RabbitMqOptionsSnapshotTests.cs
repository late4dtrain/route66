using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Capacity;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.RabbitMq.Tests.RabbitMqFluentReceiveTests;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqOptionsSnapshotTests
{
    [Theory]
    [InlineData("PublisherPool:Size", "-1")]
    [InlineData("PublisherPool:Size", "65536")]
    [InlineData("PublisherPool:IdleTimeout", "00:00:00")]
    [InlineData("PublisherPool:RentalTimeout", "-00:00:01")]
    [InlineData("PublisherPool:ShutdownTimeout", "00:00:00")]
    [InlineData("PublisherPool:Misspelled", "2")]
    [InlineData("PublisherPool", "enabled")]
    [InlineData("Capacity:Misspelled", "2")]
    [InlineData("QueryLimits:Misspelled", "2")]
    [InlineData("QueryLimits:MaxPending", "")]
    [InlineData("QueryLimits:TotalTimeout:Seconds", "1")]
    [InlineData("PrefetchCount", "0")]
    [InlineData("PrefetchCount", "")]
    [InlineData("PrefetchCount:Invalid", "5")]
    [InlineData("MaxConcurrentMessages:Invalid", "5")]
    public void InvalidCapacitySettingsFailDuringRegistration(string setting, string value)
    {
        var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionString"] = ConnectionString,
            [setting] = value
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(routes => routes.UseRabbitMq(section)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryLimitsIsolateReplyChannelsOnASharedConnection(bool limited)
    {
        var first = new Route66RabbitMqOptions
        {
            ConnectionString = ConnectionString,
            QueryLimits = limited ? new BrokerQueryOptions { MaxPending = 4 } : null
        };
        var second = first.Snapshot();
        await using var cache = new RabbitMqConnectionCache();
        cache.GetConnection(second).ShouldBeSameAs(cache.GetConnection(first));
        var channel = cache.GetQueryChannel(first, null, Route66Metrics.Shared);
        cache.GetQueryChannel(first, null, Route66Metrics.Shared).ShouldBeSameAs(channel);
        var other = cache.GetQueryChannel(second, null, Route66Metrics.Shared);
        if (limited) other.ShouldNotBeSameAs(channel);
        else other.ShouldBeSameAs(channel);
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public async Task RegistrationIsolatesPublisherSettingsAndSharesTheGateForOneDestination(bool configured, string queue)
    {
        var settings = new Route66RabbitMqOptions { ConnectionString = ConnectionString };
        if (configured)
        {
            var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionString"] = ConnectionString,
                ["PrefetchCount"] = "11",
                ["PublisherPool:Size"] = "2",
                ["PublisherPool:IdleTimeout"] = "00:00:07",
                ["PublisherPool:RentalTimeout"] = "00:00:08",
                ["PublisherPool:ShutdownTimeout"] = "00:00:09",
                ["Capacity:MaxInFlight"] = "3",
                ["QueryLimits:MaxPending"] = "5",
                ["QueryLimits:TotalTimeout"] = "00:00:03",
                ["QueryLimits:ShutdownTimeout"] = "00:00:02"
            }).Build();
            new ServiceCollection().AddRoute66(routes => routes.UseRabbitMq(section, options => settings = options));
        }
        else
        {
            settings.PrefetchCount = 11;
            settings.PublisherPool.Size = 2;
            settings.PublisherPool.IdleTimeout = TimeSpan.FromSeconds(7);
            settings.PublisherPool.RentalTimeout = TimeSpan.FromSeconds(8);
            settings.PublisherPool.ShutdownTimeout = TimeSpan.FromSeconds(9);
            settings.Capacity = new BrokerCapacityOptions { MaxInFlight = 3 };
            settings.QueryLimits = new BrokerQueryOptions
            {
                MaxPending = 5,
                TotalTimeout = TimeSpan.FromSeconds(3),
                ShutdownTimeout = TimeSpan.FromSeconds(2)
            };
        }
        var snapshot = settings.Snapshot();
        settings.PrefetchCount = 1;
        settings.PublisherPool.Size = 1;
        settings.Capacity!.MaxInFlight = 1;
        settings.QueryLimits!.MaxPending = 1;
        snapshot.QueryLimits!.MaxPending.ShouldBe(5);
        snapshot.QueryLimits.TotalTimeout.ShouldBe(TimeSpan.FromSeconds(3));
        snapshot.QueryLimits.ShutdownTimeout.ShouldBe(TimeSpan.FromSeconds(2));
        snapshot.PrefetchCount.ShouldBe((ushort)11);
        snapshot.PublisherPool.Size.ShouldBe(2);
        snapshot.PublisherPool.IdleTimeout.ShouldBe(TimeSpan.FromSeconds(7));
        snapshot.PublisherPool.RentalTimeout.ShouldBe(TimeSpan.FromSeconds(8));
        snapshot.PublisherPool.ShutdownTimeout.ShouldBe(TimeSpan.FromSeconds(9));
        snapshot.Capacity!.MaxInFlight.ShouldBe(3);
        await using var cache = new RabbitMqConnectionCache();
        cache.GetConnection(snapshot).ShouldNotBeSameAs(cache.GetConnection(settings.Snapshot()));
        var gate = cache.GetGate(snapshot, string.Empty, queue).ShouldNotBeNull();
        cache.GetGate(snapshot, string.Empty, queue).ShouldBeSameAs(gate);
        cache.GetGate(snapshot, queue, string.Empty).ShouldNotBeSameAs(gate);
        cache.GetGate(snapshot, string.Empty, queue + "-other").ShouldNotBeSameAs(gate);
        await cache.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => gate.EnterAsync(default));
        Assert.Throws<ObjectDisposedException>(() => cache.GetGate(snapshot, string.Empty, queue));
        Assert.Throws<ObjectDisposedException>(() => cache.GetConnection(snapshot));
    }

    [Theory]
    [InlineAutoData(false, "timeout")]
    [InlineAutoData(true, "timeout")]
    [InlineAutoData(false, "endpoint")]
    [InlineAutoData(true, "endpoint")]
    [InlineAutoData(false, "entities")]
    [InlineAutoData(true, "entities")]
    public async Task RetainedOptionsCannotChangeAnUnresolvedProvider(bool configured, string mutation, Guid id)
    {
        await using var scenario = new Scenario();
        this.Given(_ => scenario.GivenAnUnresolvedProvider(configured, id))
            .When(_ => scenario.WhenEditingTheOriginalOptions(mutation))
            .Then(_ => scenario.ThenTheValidatedRoutesStillResolve())
            .And(_ => scenario.ThenOnlyTheOriginalEntitiesAreProvisioned(id))
            .BDDfy();
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private Route66RabbitMqOptions _options = null!;
        private RabbitMqReceiveQueueBuilder _queue = null!;
        private ServiceProvider _provider = null!;

        public void GivenAnUnresolvedProvider(bool configured, Guid id)
        {
            var services = new ServiceCollection();
            services.AddRoute66(routes =>
            {
                if (configured)
                {
                    var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionString"] = ConnectionString,
                        ["EnsureCreated"] = "true"
                    }).Build();
                    routes.UseRabbitMq(section, Configure);
                }
                else
                {
                    routes.UseRabbitMq(ConnectionString, Configure).EnsureCreated();
                }
            });
            _provider = services.BuildServiceProvider(validateScopes: true);

            void Configure(Route66RabbitMqOptions options)
            {
                _options = options;
                options.Query<FindOrder>().To(id.ToString());
                _queue = options.Receive<OrderPlaced>().From("orders").BoundTo("placed");
            }
        }

        public void WhenEditingTheOriginalOptions(string mutation)
        {
            if (mutation == "timeout")
            {
                _options.QueryTimeout = TimeSpan.Zero;
            }
            else if (mutation == "endpoint")
            {
                _options.ConnectionString = string.Empty;
            }
            else
            {
                _queue.BoundTo("extra");
                _options.Send<PlaceOrder>().To("late");
            }
        }

        public void ThenTheValidatedRoutesStillResolve()
        {
            _provider.GetRequiredService<IQueryRouter>().ShouldNotBeNull();
            _provider.GetRequiredService<RabbitMqReceiveLoop>().ShouldNotBeNull();
        }

        public void ThenOnlyTheOriginalEntitiesAreProvisioned(Guid id)
        {
            var entities = _provider.GetRequiredService<RabbitMqEntities>();
            entities.QueueNames.ShouldBe(new[] { id.ToString(), "orders" }, ignoreOrder: true);
            entities.Bindings.ShouldHaveSingleItem().ExchangeName.ShouldBe("placed");
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }
}
