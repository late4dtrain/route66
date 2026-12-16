using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using static Late4dTrain.Route66.Sagas.Tests.Fixtures.SagaRegistrationFixture;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaDefinitionRegistrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Add_RejectsTheSameSagaAndStateEvenWithDifferentNames(bool separateCalls)
    {
        var services = new ServiceCollection();
        void AddSaga(Route66SagaOptions sagas, string name) =>
            sagas.Add<TableSaga, TableState>().Named(name).StartsWith<GuestSeated>(message => message.TableNumber);

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            services.AddRoute66(routes => routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                AddSaga(sagas, "one");
                if (!separateCalls)
                {
                    AddSaga(sagas, "two");
                }
            }));
            if (separateCalls)
            {
                services.AddRoute66(routes => routes.UseSagas(sagas => AddSaga(sagas, "two")));
            }
        });

        Assert.Contains("already registered", error.Message);
        Assert.Contains(nameof(TableSaga), error.Message);
        Assert.Contains(nameof(TableState), error.Message);
        Assert.Single(services, descriptor => descriptor.ServiceType == typeof(IEventHandler<GuestSeated>));
    }

    [Fact]
    public void Named_RejectsANameUsedByAnotherDefinitionInTheSameCall()
    {
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes => routes.UseSagas(sagas =>
        {
            sagas.UseInMemoryStore();
            sagas.Add<TableSaga, TableState>().Named("tables").StartsWith<GuestSeated>(message => message.TableNumber);
            sagas.Add<GuestCountSaga, TableState>().StartsWith<GuestSeated>(message => message.TableNumber).Named("tables");
        })));

        Assert.Contains("saga name 'tables'", error.Message);
        Assert.Contains(nameof(TableSaga), error.Message);
        Assert.Contains(nameof(GuestCountSaga), error.Message);
    }

    [Fact]
    public void Named_RejectsTheDefaultNameOfAnEarlierDefinition()
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseSagas(sagas =>
        {
            sagas.UseInMemoryStore();
            sagas.Add<TableSaga, TableState>().StartsWith<GuestSeated>(message => message.TableNumber);
        }));

        var error = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes => routes.UseSagas(sagas =>
            sagas.Add<GuestCountSaga, TableState>()
                .StartsWith<GuestSeated>(message => message.TableNumber)
                .Named(typeof(TableSaga).FullName!))));

        Assert.Contains($"saga name '{typeof(TableSaga).FullName}'", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddRoute66_RejectsACommandHandlerAndSagaAcrossCallsInEitherOrder(bool sagaFirst)
    {
        var services = new ServiceCollection();
        Action<Route66Builder> saga = routes => routes.UseSagas(sagas =>
        {
            sagas.UseInMemoryStore();
            sagas.Add<SeatingSaga, TableState>().StartsWith<SeatGuest>(message => message.TableNumber);
        });
        Action<Route66Builder> direct = routes => routes.UseDirect(options =>
            options.Receive<SeatGuest>().WithHandler<SeatGuestHandler>());

        services.AddRoute66(sagaFirst ? saga : direct);
        var error = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(sagaFirst ? direct : saga));

        Assert.Contains("Multiple command handlers", error.Message);
        Assert.Contains(nameof(SeatGuest), error.Message);
    }

    [Fact]
    public void AddRoute66_RejectsASecondCommandHandlerForAnEarlierSagaWithoutADirectRoute()
    {
        var services = new ServiceCollection();
        services.AddRoute66(routes => routes.UseSagas(sagas =>
        {
            sagas.UseInMemoryStore();
            sagas.Add<SeatingSaga, TableState>().StartsWith<SeatGuest>(message => message.TableNumber);
        }));

        var error = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(routes =>
            routes.Services.AddTransient<ICommandHandler<SeatGuest>, SeatGuestHandler>()));

        Assert.Contains("Multiple command handlers", error.Message);
    }

    [Fact]
    public async Task AddRoute66_AllowsDifferentStateTypesAndFinalNamesToHandleTheSameEvent()
    {
        var services = new ServiceCollection();
        var projection = new GuestProjection();
        services.AddSingleton<IEventHandler<GuestSeated>>(projection);
        services.AddRoute66(routes =>
        {
            routes.UseDirect(direct => direct.Publish<GuestSeated>());
            routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<GuestCountSaga, TableState>().Named("tables").StartsWith<GuestSeated>(message => message.TableNumber);
            });
        });
        services.AddRoute66(routes => routes.UseSagas(sagas =>
            sagas.Add<GuestCountSaga, OtherState>()
                .Named("tables")
                .StartsWith<GuestSeated>(message => message.TableNumber)
                .Named("guests")));

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IEventRouter>().PublishAsync(new GuestSeated(7));

        var store = provider.GetRequiredService<ISagaStateStore>();
        Assert.NotNull((await store.FindAsync("tables", "7"))?.State);
        Assert.NotNull((await store.FindAsync("guests", "7"))?.State);
        Assert.Equal(1, projection.Count);
    }

    public sealed class OtherState { }

    public sealed class GuestCountSaga : IStartSagaHandler<TableState, GuestSeated>, IStartSagaHandler<OtherState, GuestSeated>
    {
        public Task HandleAsync(ISagaContext<TableState, GuestSeated> context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task HandleAsync(ISagaContext<OtherState, GuestSeated> context, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class GuestProjection : IEventHandler<GuestSeated>
    {
        public int Count { get; private set; }

        public Task HandleAsync(IMessageContext<GuestSeated> context, CancellationToken cancellationToken = default)
        {
            Count++;
            return Task.CompletedTask;
        }
    }
}
