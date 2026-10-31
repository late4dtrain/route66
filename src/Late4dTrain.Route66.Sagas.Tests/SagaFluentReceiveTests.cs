using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaFluentReceiveTests
{
    [Fact]
    public void Receive_UsesTheAdapterRegisteredBySagaMapping()
    {
        var services = new ServiceCollection();
        services.AddRoute66(route66 =>
        {
            route66.UseInProcess(inProcess =>
                inProcess.Receive<SagaRegistrationFixture.SeatGuest>().FromDependencyInjection());
            route66.UseSagas(sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<SagaRegistrationFixture.SeatingSaga, SagaRegistrationFixture.TableState>()
                    .StartsWith<SagaRegistrationFixture.SeatGuest>(message => message.TableNumber);
            });
        });

        Assert.Single(services, descriptor =>
            descriptor.ServiceType == typeof(ICommandHandler<SagaRegistrationFixture.SeatGuest>));
    }

    [Fact]
    public void Receive_OrdinaryCommandHandlerAndSagaAdapterStillConflict()
    {
        var services = new ServiceCollection();
        var exception = Assert.Throws<InvalidOperationException>(() => services.AddRoute66(route66 =>
        {
            route66.UseInProcess(inProcess => inProcess.Receive<SagaRegistrationFixture.SeatGuest>()
                .WithHandler<SagaRegistrationFixture.SeatGuestHandler>()
                .FromDependencyInjection());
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
