using System.Text;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas.SqlServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public class SagaConfigurationFixture
{
    private readonly ServiceCollection _services = new();
    private IConfiguration? _configuration;
    private ServiceProvider? _serviceProvider;
    private SqlServerSagaStoreOptions? _storeOptions;
    private Action? _action;

    public void GivenAppSettings(string json)
    {
        _configuration = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build()
            .GetSection("Route66");
    }

    public void WhenSagasAreAddedWithTheSqlServerStoreFromConfiguration()
    {
        WhenAddingSagasWithTheSqlServerStoreFromConfiguration();
        _action!();
        _serviceProvider = _services.BuildServiceProvider();
    }

    public void WhenAddingSagasWithTheSqlServerStoreFromConfiguration()
    {
        _action = () => _services.AddRoute66(_configuration!, route66 => route66.UseSagas(sagas =>
        {
            sagas.UseSqlServerStore(storeOptions => _storeOptions = storeOptions);
            sagas.Add<CheckoutSaga, CheckoutState>().StartsWith<OrderPlaced>(message => message.OrderId);
        }));
    }

    public void ThenTheSagaSettingsShouldComeFromConfiguration()
    {
        _serviceProvider!.GetRequiredService<SagaSettings>().HandledMessageIdsToKeep.ShouldBe(3);
        _serviceProvider!.GetRequiredService<SagaUnsentMessageResender>().ResendAfter.ShouldBe(TimeSpan.FromSeconds(5));
    }

    public void ThenTheStoreShouldBeBoundFromItsSection()
    {
        _storeOptions!.ConnectionString.ShouldBe("Server=localhost;Database=route66;Integrated Security=true");
        _storeOptions.Schema.ShouldBe("sagas");
        _storeOptions.TableName.ShouldBe("Checkout");
        _serviceProvider!.GetRequiredService<ISagaStateStore>().ShouldBeOfType<SqlServerSagaStateStore>();
    }

    public void ThenItsTableShouldBeCreatedBeforeAnythingElseStarts()
    {
        _serviceProvider!.GetServices<IHostedService>().First().GetType().Name.ShouldBe("SagaStoreSchemaHostedService");
    }

    public void ThenItShouldFailWith(string message)
    {
        _action.ShouldNotBeNull().ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage(message);
    }

    public sealed record OrderPlaced(Guid OrderId) : IEvent;

    public sealed class CheckoutState
    {
        public decimal Total { get; set; }
    }

    public sealed class CheckoutSaga : IStartSagaHandler<CheckoutState, OrderPlaced>
    {
        public Task HandleAsync(ISagaContext<CheckoutState, OrderPlaced> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
