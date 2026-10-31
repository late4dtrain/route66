using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaFluentReceiveTests
{
    [Fact]
    public void Send_UsesTheAdapterRegisteredBySagaMapping()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 =>
        {
            route66.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<SagaRegistrationFixture.SeatingSaga, SagaRegistrationFixture.TableState>()
                    .StartsWith<SagaRegistrationFixture.SeatGuest>(message => message.TableNumber);
            });
            route66.UseDirect(direct =>
                direct.Receive<SagaRegistrationFixture.SeatGuest>());
        });

        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(ICommandHandler<SagaRegistrationFixture.SeatGuest>));
    }

    [Fact]
    public void Send_OrdinaryCommandHandlerAndSagaAdapterStillConflict()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
        {
            route66.UseDirect(direct =>
            {
                direct.Receive<SagaRegistrationFixture.SeatGuest>()
                    .WithHandler<SagaRegistrationFixture.SeatGuestHandler>();
                direct.Send<SagaRegistrationFixture.SeatGuest>();
            });
            route66.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<SagaRegistrationFixture.SeatingSaga, SagaRegistrationFixture.TableState>()
                    .StartsWith<SagaRegistrationFixture.SeatGuest>(message => message.TableNumber);
            });
        }));

        Assert.Contains("Multiple command handlers", exception.Message);
    }
}
