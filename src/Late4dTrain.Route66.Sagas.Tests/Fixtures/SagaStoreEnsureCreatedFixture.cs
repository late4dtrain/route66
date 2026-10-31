using FluentAssertions;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public class SagaStoreEnsureCreatedFixture
{
    private SchemaRecordingStore? _store;
    private ServiceProvider? _serviceProvider;
    private Func<Task>? _ensureAction;

    public void GivenAStoreThatRecordsSchemaCreation()
    {
        _store = new SchemaRecordingStore();
    }

    public void WhenChoosingItWithEnsureCreatedTwice()
    {
        Build(sagas =>
        {
            var store = _store!;
            sagas.UseStore(_ => store).EnsureCreated().EnsureCreated();
        });
    }

    public void WhenChoosingItWithoutEnsureCreated()
    {
        Build(sagas =>
        {
            var store = _store!;
            sagas.UseStore(_ => store);
        });
    }

    public void WhenEnsuringAStoreWithoutASchemaOfItsOwnIsCreated()
    {
        Build(sagas => sagas.UseStore<StoreWithoutSchema>());
        var serviceProvider = _serviceProvider!;
        _ensureAction = () => serviceProvider.EnsureSagaStoreCreatedAsync();
    }

    public void AndTheHostedServicesStart()
    {
        foreach (var hostedService in _serviceProvider!.GetServices<IHostedService>().Take(1))
        {
            hostedService.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }

    public void AndEnsuringTheSagaStoreIsCreatedFromTheServiceProvider()
    {
        _serviceProvider!.EnsureSagaStoreCreatedAsync().GetAwaiter().GetResult();
    }

    public void ThenTheSchemaServiceShouldBeTheFirstHostedServiceAndRegisteredOnce()
    {
        var hostedServices = _serviceProvider!.GetServices<IHostedService>().ToList();

        hostedServices.First().GetType().Name.Should().Be("SagaStoreSchemaHostedService");
        hostedServices.Count(hostedService => hostedService.GetType().Name == "SagaStoreSchemaHostedService").Should().Be(1);
    }

    public void ThenTheSchemaShouldHaveBeenCreatedOnce()
    {
        _store!.TimesCreated.Should().Be(1);
    }

    public void ThenItShouldFailBecauseTheStoreCantCreateItsSchema()
    {
        _ensureAction.Should().NotBeNull();

        _ensureAction!.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("The saga store *StoreWithoutSchema can't create its own schema: it doesn't implement ISagaStoreSchema.*")
            .GetAwaiter()
            .GetResult();
    }

    private void Build(Action<Route66SagaOptions> chooseStore)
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

        _serviceProvider = services.BuildServiceProvider();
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

    public sealed class SchemaRecordingStore : InMemorySagaStateStore, ISagaStoreSchema
    {
        public int TimesCreated { get; private set; }

        Task ISagaStoreSchema.EnsureCreatedAsync(CancellationToken cancellationToken)
        {
            TimesCreated++;
            return Task.CompletedTask;
        }
    }

    // A custom store that leaves its schema to the application.
    public sealed class StoreWithoutSchema : ISagaStateStore
    {
        public Task<StoredSagaState?> FindAsync(string sagaName, string sagaKey, CancellationToken cancellationToken = default) => Task.FromResult<StoredSagaState?>(null);
        public Task<string> InsertAsync(string sagaName, string sagaKey, SagaRecord record, CancellationToken cancellationToken = default) => Task.FromResult("1");
        public Task<string> UpdateAsync(string sagaName, string sagaKey, SagaRecord record, string version, CancellationToken cancellationToken = default) => Task.FromResult("2");
        public Task DeleteAsync(string sagaName, string sagaKey, string version, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<SagaIdentity>> FindWithUnsentMessagesAsync(DateTimeOffset changedBefore, int maxCount, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SagaIdentity>>(Array.Empty<SagaIdentity>());
    }
}
