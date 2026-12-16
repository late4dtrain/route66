using AutoFixture.Xunit2;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Sagas.Tests.Fixtures.SagaRegistrationFixture;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaFluentReceiveTests
{
    [Theory]
    [AutoData]
    public void Send_UsesTheAdapterRegisteredBySagaMapping(ReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenASagaMappingForSeatGuest())
            .When(_ => fixture.WhenReceivingWithoutAnExplicitHandler())
            .Then(_ => fixture.ThenOnlyTheSagaAdapterIsRegistered())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Send_OrdinaryCommandHandlerAndSagaAdapterStillConflict(ReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenASagaMappingForSeatGuest())
            .When(_ => fixture.WhenReceivingWithAnOrdinaryHandler())
            .Then(_ => fixture.ThenTheConflictingHandlersAreReported())
            .BDDfy();
    }

    public sealed class ReceiveFixture
    {
        private readonly ServiceCollection _services = new();
        private Action<Route66SagaOptions> _mapping = null!;
        private Exception? _error;

        public void GivenASagaMappingForSeatGuest()
        {
            _mapping = sagas =>
            {
                sagas.UseInMemoryStore();
                sagas.Add<SeatingSaga, TableState>().StartsWith<SeatGuest>(message => message.TableNumber);
            };
        }

        public void WhenReceivingWithoutAnExplicitHandler()
        {
            _services.AddRoute66(routes =>
            {
                routes.UseSagas(_mapping);
                routes.UseDirect(direct => direct.Receive<SeatGuest>());
            });
        }

        public void ThenOnlyTheSagaAdapterIsRegistered() =>
            _services.Where(descriptor => descriptor.ServiceType == typeof(ICommandHandler<SeatGuest>)).ShouldHaveSingleItem();

        public void WhenReceivingWithAnOrdinaryHandler()
        {
            _error = Record.Exception(() => _services.AddRoute66(routes =>
            {
                routes.UseDirect(direct =>
                {
                    direct.Receive<SeatGuest>().WithHandler<SeatGuestHandler>();
                    direct.Send<SeatGuest>();
                });
                routes.UseSagas(_mapping);
            }));
        }

        public void ThenTheConflictingHandlersAreReported() =>
            _error.ShouldBeOfType<InvalidOperationException>().Message.ShouldContain("Multiple command handlers", Case.Sensitive);
    }
}
