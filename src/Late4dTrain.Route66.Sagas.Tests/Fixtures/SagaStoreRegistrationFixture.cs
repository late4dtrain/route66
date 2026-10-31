using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

// None of the stores connect when they are created, so the connection strings point nowhere.
public class SagaStoreRegistrationFixture
{
    private ISagaStateStore? _store;

    public void WhenChoosingTheStore(Action<Route66SagaOptions> chooseStore)
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66Options =>
        {
            route66Options.UseSagas(sagas =>
            {
                chooseStore(sagas);
                sagas.Add<TableSaga, TableState>().StartsWith<GuestSeated>(message => message.TableNumber);
            });
        });

        using var serviceProvider = services.BuildServiceProvider();
        _store = serviceProvider.GetRequiredService<ISagaStateStore>();
    }

    public void ThenTheSagaStoreShouldBeA<TStore>()
    {
        _store.Should().BeOfType<TStore>();
    }

    public sealed record GuestSeated(int TableNumber) : IEvent;

    public class TableState
    {
        public int Guests { get; set; }
    }

    public sealed class TableSaga : IStartSagaHandler<TableState, GuestSeated>
    {
        public Task HandleAsync(ISagaContext<TableState, GuestSeated> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
