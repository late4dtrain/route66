using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public void SendAsync_WhenTheQueueExists_DeliversTheCommandToIt(RabbitMqBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueThatExists())
            .When(_ => fixture.WhenSendingMakeDinnerCommand())
            .Then(_ => fixture.ThenTheQueueShouldReceiveTheCommand())
            .And(_ => fixture.ThenRoute66ShouldShutDownCleanly())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void PublishAsync_WhenAQueueIsBoundToTheExchange_DeliversTheEventToIt(RabbitMqBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenDinnerIsReadyIsPublishedToAnExchangeWithABoundQueue())
            .When(_ => fixture.WhenPublishingDinnerIsReadyEvent())
            .Then(_ => fixture.ThenTheBoundQueueShouldReceiveTheEvent())
            .And(_ => fixture.ThenRoute66ShouldShutDownCleanly())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void PublishAsync_WhenADirectCommandHandlerPublishesThroughAnInjectedRouter_ContinuesTheCommandsConversation(RabbitMqBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenADirectMakeDinnerHandlerPublishesDinnerIsReadyToAnExchangeWithABoundQueue())
            .When(_ => fixture.WhenSendingMakeDinnerCommand())
            .Then(_ => fixture.ThenTheBoundQueueShouldReceiveTheEventInTheCommandsConversation())
            .And(_ => fixture.ThenRoute66ShouldShutDownCleanly())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheQueueIsAQuorumQueue_HoldsTheCommandUntilItsDeliveryTime(RabbitMqBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQuorumQueueThatExists())
            .When(_ => fixture.WhenSchedulingMakeDinnerInTwoSeconds())
            .Then(_ => fixture.ThenTheQueueShouldReceiveTheCommandOnlyOnceTheDelayHasPassed())
            .And(_ => fixture.ThenRoute66ShouldShutDownCleanly())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public void SendAsync_WhenTheQueueDoesNotExist_ThrowsBecauseTheCommandIsUnroutable(RabbitMqBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerIsSentToAQueueThatDoesNotExist())
            .When(_ => fixture.WhenSendingMakeDinnerCommand())
            .Then(_ => fixture.ThenSendingShouldFailBecauseNoQueueReceivedTheCommand())
            .And(_ => fixture.ThenRoute66ShouldShutDownCleanly())
            .BDDfy();
    }
}
