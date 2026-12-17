using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.AzureServiceBus.Tests.ServiceBusFluentReceiveTests;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusOptionsSnapshotTests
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
        private Route66AzureServiceBusOptions _options = null!;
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
                    routes.UseAzureServiceBus(section, Configure);
                }
                else
                {
                    routes.UseAzureServiceBus(ConnectionString, Configure).EnsureCreated();
                }
            });
            _provider = services.BuildServiceProvider(validateScopes: true);

            void Configure(Route66AzureServiceBusOptions options)
            {
                _options = options;
                options.AnswerQueue = "replies";
                options.Query<FindOrder>().To(id.ToString());
                options.Receive<OrderPlaced>().From("orders");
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
                _options.AnswerQueue = string.Empty;
                _options.Send<PlaceOrder>().To("late");
            }
        }

        public void ThenTheValidatedRoutesStillResolve()
        {
            _provider.GetRequiredService<IQueryRouter>().ShouldNotBeNull();
            _provider.GetRequiredService<ServiceBusReceiveLoop>().ShouldNotBeNull();
        }

        public void ThenOnlyTheOriginalEntitiesAreProvisioned(Guid id)
        {
            var entities = _provider.GetRequiredService<ServiceBusEntities>();
            entities.QueueNames.ShouldBe(new[] { id.ToString(), "orders" }, ignoreOrder: true);
            entities.AnswerQueueName.ShouldBe("replies");
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
    }
}
