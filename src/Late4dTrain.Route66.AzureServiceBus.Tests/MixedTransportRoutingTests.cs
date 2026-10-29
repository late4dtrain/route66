using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class MixedTransportRoutingTests
{
    [Theory]
    [AutoData]
    public void SendAsync_WhenInProcessAndServiceBusAreBothConfigured_HandlesInProcessCommandLocally(MixedTransportRoutingFixture fixture)
    {
        this.Given(_ => fixture.GivenCookDinnerIsHandledInProcessAndMakeDinnerIsSentToServiceBus())
            .When(_ => fixture.WhenSendingCookDinnerCommand())
            .Then(_ => fixture.ThenTheInProcessHandlerShouldHandleCookDinner())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenInProcessAndServiceBusAreBothConfigured_SendsServiceBusCommandThroughServiceBus(MixedTransportRoutingFixture fixture)
    {
        this.Given(_ => fixture.GivenCookDinnerIsHandledInProcessAndMakeDinnerIsSentToServiceBus())
            .When(_ => fixture.WhenSendingMakeDinnerCommand())
            .Then(_ => fixture.ThenMakeDinnerShouldReachTheServiceBusTransport())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_WhenInProcessAndServiceBusAreBothConfigured_RegistersOneRouter(MixedTransportRoutingFixture fixture)
    {
        this.Given(_ => fixture.GivenCookDinnerIsHandledInProcessAndMakeDinnerIsSentToServiceBus())
            .When(_ => fixture.WhenResolvingEveryRouterInterface())
            .Then(_ => fixture.ThenEveryRouterInterfaceShouldResolveToTheSameRouter())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenTransportsAreConfiguredInSeparateAddRoute66Calls_KeepsRoutesFromBoth(MixedTransportRoutingFixture fixture)
    {
        this.Given(_ => fixture.GivenEachTransportIsConfiguredInItsOwnAddRoute66Call())
            .When(_ => fixture.WhenSendingCookDinnerCommand())
            .Then(_ => fixture.ThenTheInProcessHandlerShouldHandleCookDinner())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AddRoute66_WhenACommandIsRoutedByBothTransports_ThrowsExactlyOneRouteRequired(MixedTransportRoutingFixture fixture)
    {
        this.Given(_ => fixture.GivenCookDinnerIsRoutedByBothTransports())
            .When(_ => fixture.WhenConfiguringRoute66())
            .Then(_ => fixture.ThenConfigurationShouldFailWithMultipleRoutesError())
            .BDDfy();
    }
}
