using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusRegistrationTests
{
    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WhenRoutesAreConfigured_RunsTheConfigureCallbackOnce(ServiceBusRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToATopic())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenTheConfigureCallbackShouldHaveRunOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WhenRoutesAreConfigured_RegistersOneRouterForCommandsAndEvents(ServiceBusRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToATopic())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenCommandsAndEventsShouldShareOneRouter())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenCommandIsNotRouted_ThrowsRouteNotFound(ServiceBusRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToATopic())
            .When(_ => fixture.WhenSendingCancelDinnerCommand())
            .Then(_ => fixture.ThenSendingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsNotRouted_ThrowsRouteNotFound(ServiceBusRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToATopic())
            .When(_ => fixture.WhenPublishingDinnerCancelledEvent())
            .Then(_ => fixture.ThenPublishingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseAzureServiceBus_WhenTwoRoutedMessageTypesWouldShareAName_FailsWhenTheRouterIsBuilt(ServiceBusRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoEventsWithTheSameClassNameArePublishedUnderAMessageTypePrefix())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenBuildingTheRouterShouldFailBecauseBothEventsAreNamedTheSame())
            .BDDfy();
    }
}
