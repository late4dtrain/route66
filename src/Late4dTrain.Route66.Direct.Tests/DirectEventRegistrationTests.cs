using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectEventRegistrationTests
{
    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsRegistered_ResolvesAndExecutesSingleHandler(DirectEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenSingleDinnerCreatedHandlerIsRegisteredForDirect())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenSingleHandlerShouldBeInvokedWithThePublishedEvent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenMultipleHandlersAreRegistered_ExecutesAllHandlers(DirectEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMultipleDinnerCreatedHandlersAreRegisteredForDirect())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenAllHandlersShouldBeInvokedWithThePublishedEvent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsNotRegistered_ThrowsRouteNotFound(DirectEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenDinnerCreatedIsRegisteredButDinnerCancelledIsNot())
            .When(_ => fixture.WhenPublishingDinnerCancelledEvent())
            .Then(_ => fixture.ThenPublishingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsRegisteredWithoutHandlers_CompletesWithoutExecutingAnyHandler(DirectEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenDinnerCreatedIsRegisteredWithoutHandlers())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenPublishingShouldCompleteWithoutThrowing())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenHandlerIsAddedAfterAddRoute66_ExecutesIt(DirectEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenDinnerCreatedHandlerIsAddedToTheContainerAfterAddRoute66())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenSingleHandlerShouldBeInvokedWithThePublishedEvent())
            .BDDfy();
    }
}
