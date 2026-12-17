using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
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

    [Theory]
    [AutoData]
    public void Named_RejectsANameUsedByAnotherDefinitionInTheSameCall(DefinitionFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoDefinitionsWithTheSameName())
            .When(_ => fixture.WhenBothAreRegisteredInOneCall())
            .Then(_ => fixture.ThenTheErrorIdentifiesBothSagas())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Named_RejectsTheDefaultNameOfAnEarlierDefinition(DefinitionFixture fixture)
    {
        this.Given(_ => fixture.GivenATableSagaWithItsDefaultName())
            .When(_ => fixture.WhenAnotherSagaClaimsThatName())
            .Then(_ => fixture.ThenTheDefaultNameIsReportedAsTaken())
            .BDDfy();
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

    [Theory]
    [AutoData]
    public void AddRoute66_RejectsASecondCommandHandlerForAnEarlierSagaWithoutADirectRoute(DefinitionFixture fixture)
    {
        this.Given(_ => fixture.GivenACommandSagaWithoutADirectRoute())
            .When(_ => fixture.WhenAnotherHandlerIsRegisteredForItsCommand())
            .Then(_ => fixture.ThenTheCommandIsReportedAsAmbiguous())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task AddRoute66_AllowsDifferentStateTypesAndFinalNamesToHandleTheSameEvent(DefinitionFixture fixture)
    {
        await using (fixture)
        {
            this.Given(_ => fixture.GivenTwoStateTypesWithDistinctFinalNames())
                .When(_ => fixture.WhenAGuestIsSeated())
                .Then(_ => fixture.ThenBothSagasAndTheProjectionHandleTheEvent())
                .BDDfy();
        }
    }

    public sealed class DefinitionFixture : IAsyncDisposable
    {
        private readonly ServiceCollection _services = new();
        private readonly GuestProjection _projection = new();
        private Action<Route66SagaOptions> _configure = null!;
        private Exception? _error;
        private ServiceProvider _provider = null!;

        public void GivenTwoDefinitionsWithTheSameName()
        {
            _configure = sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<TableSaga, TableState>().Named("tables").StartsWith<GuestSeated>(message => message.TableNumber);
                sagas.Add<GuestCountSaga, TableState>().StartsWith<GuestSeated>(message => message.TableNumber).Named("tables");
            };
        }

        public void WhenBothAreRegisteredInOneCall() =>
            _error = Record.Exception(() => _services.AddRoute66(routes => routes.UseSagas(_configure)));

        public void ThenTheErrorIdentifiesBothSagas()
        {
            var message = _error.ShouldBeOfType<InvalidOperationException>().Message;
            message.ShouldContain("saga name 'tables'", Case.Sensitive);
            message.ShouldContain(nameof(TableSaga), Case.Sensitive);
            message.ShouldContain(nameof(GuestCountSaga), Case.Sensitive);
        }

        public void GivenATableSagaWithItsDefaultName()
        {
            _services.AddRoute66(routes => routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<TableSaga, TableState>().StartsWith<GuestSeated>(message => message.TableNumber);
            }));
        }

        public void WhenAnotherSagaClaimsThatName()
        {
            _error = Record.Exception(() => _services.AddRoute66(routes => routes.UseSagas(sagas =>
                sagas.Add<GuestCountSaga, TableState>()
                    .StartsWith<GuestSeated>(message => message.TableNumber)
                    .Named(typeof(TableSaga).FullName!))));
        }

        public void ThenTheDefaultNameIsReportedAsTaken() =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain($"saga name '{typeof(TableSaga).FullName}'", Case.Sensitive);

        public void GivenACommandSagaWithoutADirectRoute()
        {
            _services.AddRoute66(routes => routes.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<SeatingSaga, TableState>().StartsWith<SeatGuest>(message => message.TableNumber);
            }));
        }

        public void WhenAnotherHandlerIsRegisteredForItsCommand()
        {
            _error = Record.Exception(() => _services.AddRoute66(routes =>
                routes.Services.AddTransient<ICommandHandler<SeatGuest>, SeatGuestHandler>()));
        }

        public void ThenTheCommandIsReportedAsAmbiguous() =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("Multiple command handlers", Case.Sensitive);

        public void GivenTwoStateTypesWithDistinctFinalNames()
        {
            _services.AddSingleton<IEventHandler<GuestSeated>>(_projection);
            _services.AddRoute66(routes =>
            {
                routes.UseDirect(direct => direct.Publish<GuestSeated>());
                routes.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<GuestCountSaga, TableState>().Named("tables").StartsWith<GuestSeated>(message => message.TableNumber);
                });
            });
            _services.AddRoute66(routes => routes.UseSagas(sagas =>
                sagas.Add<GuestCountSaga, OtherState>()
                    .Named("tables")
                    .StartsWith<GuestSeated>(message => message.TableNumber)
                    .Named("guests")));
        }

        public async Task WhenAGuestIsSeated()
        {
            _provider = _services.BuildServiceProvider();
            await _provider.GetRequiredService<IEventRouter>().PublishAsync(new GuestSeated(7));
        }

        public async Task ThenBothSagasAndTheProjectionHandleTheEvent()
        {
            var store = _provider.GetRequiredService<ISagaStateStore>();
            (await store.FindAsync("tables", "7")).ShouldNotBeNull().State.ShouldNotBeNull();
            (await store.FindAsync("guests", "7")).ShouldNotBeNull().State.ShouldNotBeNull();
            _projection.Count.ShouldBe(1);
        }

        public ValueTask DisposeAsync() => _provider?.DisposeAsync() ?? default;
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
