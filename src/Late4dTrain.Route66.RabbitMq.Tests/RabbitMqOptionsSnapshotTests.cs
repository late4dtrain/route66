using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.RabbitMq.Tests.RabbitMqFluentReceiveTests;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqOptionsSnapshotTests
{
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
