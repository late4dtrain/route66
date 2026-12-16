using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public class SagaRegistrationFixture
{
    private Action? _registerAction;

    public void WhenRegisteringASagaWithoutAStore()
    {
        Register(sagas => sagas.Add<TableSaga, TableState>().StartsWith<GuestSeated>(message => message.TableNumber), withStore: false);
    }

    public void WhenMappingAMessageTheSagaHasNoStepFor()
    {
        Register(sagas => sagas.Add<TableSaga, TableState>()
            .StartsWith<GuestSeated>(message => message.TableNumber)
            .ContinuesWith<DinnerServed>(message => message.TableNumber));
    }

    public void WhenRegisteringASagaThatOnlyContinues()
    {
        Register(sagas => sagas.Add<ContinueOnlySaga, TableState>().ContinuesWith<GuestSeated>(message => message.TableNumber));
    }

    public void WhenMappingAStartingHandlerAsAContinuation()
    {
        Register(sagas => sagas.Add<SeatingSaga, TableState>().ContinuesWith<SeatGuest>(message => message.TableNumber));
    }

    public void WhenMappingTheSameMessageTwice()
    {
        Register(sagas => sagas.Add<TableSaga, TableState>()
            .StartsWith<GuestSeated>(message => message.TableNumber)
            .StartsWith<GuestSeated>(message => message.TableNumber));
    }

    public void WhenASagaStartsWithACommandThatAlreadyHasAHandler()
    {
        _registerAction = () =>
        {
            var services = new ServiceCollection();
            services.AddTransient<ICommandHandler<SeatGuest>, SeatGuestHandler>();
            services.AddRoute66(route66Options =>
            {
                route66Options.UseDirect(direct => direct.Send<SeatGuest>());
                route66Options.UseSagas(sagas =>
                {
                    sagas.UseInMemoryStore();
                    sagas.Add<SeatingSaga, TableState>().StartsWith<SeatGuest>(message => message.TableNumber);
                });
            });
        };
    }

    public void ThenRegistrationShouldFailWith(string message)
    {
        _registerAction.ShouldNotBeNull();

        _registerAction!.ShouldThrow<InvalidOperationException>().Message.ShouldMatchMessage(message);
    }

    private void Register(Action<Route66SagaOptions> configureSagas, bool withStore = true)
    {
        _registerAction = () => new ServiceCollection().AddRoute66(route66Options =>
        {
            route66Options.UseSagas(sagas =>
            {
                if (withStore)
                {
                    sagas.UseInMemoryStore();
                }

                configureSagas(sagas);
            });
        });
    }

    public sealed record GuestSeated(int TableNumber) : IEvent;

    public sealed record DinnerServed(int TableNumber) : IEvent;

    public sealed record SeatGuest(int TableNumber) : ICommand;

    public class TableState
    {
        public int Guests { get; set; }
    }

    public sealed class TableSaga : IStartSagaHandler<TableState, GuestSeated>
    {
        public Task HandleAsync(ISagaContext<TableState, GuestSeated> context, CancellationToken cancellationToken = default)
        {
            context.State.Guests++;
            return Task.CompletedTask;
        }
    }

    public sealed class SeatingSaga : IStartSagaHandler<TableState, SeatGuest>
    {
        public Task HandleAsync(ISagaContext<TableState, SeatGuest> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    public sealed class ContinueOnlySaga : IContinueSagaHandler<TableState, GuestSeated>
    {
        public Task HandleAsync(ISagaContext<TableState, GuestSeated> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    public sealed class SeatGuestHandler : ICommandHandler<SeatGuest>
    {
        public Task HandleAsync(IMessageContext<SeatGuest> context, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }
}
