using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessEventRegistrationTests
{
    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsRegistered_ResolvesAndExecutesSingleHandler(InProcessEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenSingleDinnerCreatedHandlerIsRegisteredForInProcess())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenSingleHandlerShouldBeInvokedWithThePublishedEvent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenMultipleHandlersAreRegistered_ExecutesAllHandlers(InProcessEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMultipleDinnerCreatedHandlersAreRegisteredForInProcess())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenAllHandlersShouldBeInvokedWithThePublishedEvent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsNotRegistered_ThrowsRouteNotFound(InProcessEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenDinnerCreatedIsRegisteredButDinnerCancelledIsNot())
            .When(_ => fixture.WhenPublishingDinnerCancelledEvent())
            .Then(_ => fixture.ThenPublishingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsRegisteredWithoutHandlers_CompletesWithoutExecutingAnyHandler(InProcessEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenDinnerCreatedIsRegisteredWithoutHandlers())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenPublishingShouldCompleteWithoutThrowing())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenHandlerIsAddedAfterAddRoute66_ExecutesIt(InProcessEventRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenDinnerCreatedHandlerIsAddedToTheContainerAfterAddRoute66())
            .When(_ => fixture.WhenPublishingDinnerCreatedEvent())
            .Then(_ => fixture.ThenSingleHandlerShouldBeInvokedWithThePublishedEvent())
            .BDDfy();
    }
}
