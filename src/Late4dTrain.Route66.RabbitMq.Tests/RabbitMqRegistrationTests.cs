using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqRegistrationTests
{
    [Theory]
    [AutoData]
    public void UseRabbitMq_WhenRoutesAreConfigured_RunsTheConfigureCallbackOnce(RabbitMqRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToAnExchange())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenTheConfigureCallbackShouldHaveRunOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseRabbitMq_WhenRoutesAreConfigured_RegistersOneRouterForCommandsAndEvents(RabbitMqRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToAnExchange())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenCommandsAndEventsShouldShareOneRouter())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_WhenCommandIsNotRouted_ThrowsRouteNotFound(RabbitMqRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToAnExchange())
            .When(_ => fixture.WhenSendingCancelDinnerCommand())
            .Then(_ => fixture.ThenSendingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenEventIsNotRouted_ThrowsRouteNotFound(RabbitMqRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueAndDinnerIsReadyIsPublishedToAnExchange())
            .When(_ => fixture.WhenPublishingDinnerCancelledEvent())
            .Then(_ => fixture.ThenPublishingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseRabbitMq_WhenTwoRoutedMessageTypesWouldShareAName_FailsWhenTheRouterIsBuilt(RabbitMqRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoEventsWithTheSameClassNameArePublishedUnderAMessageTypePrefix())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenBuildingTheRouterShouldFailBecauseBothEventsAreNamedTheSame())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void UseRabbitMq_WhenADirectMessageHasTheSameClassName_DoesNotClash(RabbitMqRegistrationFixture fixture)
    {
        this.Given(_ => fixture.GivenOneEventIsPublishedToRabbitMqAndOneWithTheSameClassNameDirect())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenTheRouterShouldBuild())
            .BDDfy();
    }
}
