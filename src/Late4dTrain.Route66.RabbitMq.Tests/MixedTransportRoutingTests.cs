using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class MixedTransportRoutingTests
{
    [Theory]
    [AutoData]
    public void SendAsync_WhenDirectAndRabbitMqAreBothConfigured_HandlesDirectCommandDirectly(MixedTransportRoutingFixture fixture)
    {
        this.Given(_ => fixture.GivenCookDinnerIsHandledDirectAndMakeDinnerIsSentToRabbitMq())
            .When(_ => fixture.WhenSendingCookDinnerCommand())
            .Then(_ => fixture.ThenTheDirectHandlerShouldHandleCookDinner())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenDirectAndRabbitMqAreBothConfigured_SendsRabbitMqCommandThroughRabbitMq(MixedTransportRoutingFixture fixture)
    {
        this.Given(_ => fixture.GivenCookDinnerIsHandledDirectAndMakeDinnerIsSentToRabbitMq())
            .When(_ => fixture.WhenSendingMakeDinnerCommand())
            .Then(_ => fixture.ThenMakeDinnerShouldReachTheRabbitMqTransport())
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
