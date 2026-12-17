using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public async Task PooledBatchesStopAtMandatoryReturnsAndRecoverAfterBinding(Guid id)
    {
        await using var fixture = new RabbitMqRequiredRouteFixture();
        this.Given(_ => fixture.GivenAPooledExchange())
            .When(_ => fixture.WhenSendingAnUnroutableBatchAndRestoringItsBinding(id))
            .Then(_ => fixture.ThenTheBatchStoppedAtTheReturn())
            .And(_ => fixture.ThenTheBrokerConfirmedTheRetriedBatchInOrder())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public async Task AnUnboundExchangeReturnsARequiredEvent(bool configured, bool scheduled, Guid id)
    {
        await using var fixture = new RabbitMqRequiredRouteFixture();
        this.Given(_ => fixture.GivenAnExchange(configured, false))
            .When(_ => fixture.WhenPublishing(id, scheduled))
            .Then(_ => fixture.ThenTheBrokerReturnedTheEvent())
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [InlineAutoData(1, false)]
    [InlineAutoData(2, false)]
    [InlineAutoData(1, true)]
    public async Task ARequiredEventReachesEveryMatchingQueue(int queues, bool alternate, Guid id)
    {
        await using var fixture = new RabbitMqRequiredRouteFixture();
        this.Given(_ => fixture.GivenAnExchange(false, alternate))
            .And(_ => fixture.GivenBoundQueues(queues))
            .When(_ => fixture.WhenPublishing(id, false))
            .Then(_ => fixture.ThenEveryQueueReceivedOneCopy(id))
            .BDDfy();
    }

    [RabbitMqBrokerTheory]
    [AutoData]
    public async Task ACommittedReturnedEventIsRetriedAfterItsBindingIsRestored(Guid id)
    {
        await using var fixture = new RabbitMqRequiredRouteFixture();
        this.Given(_ => fixture.GivenAnExchange(true, false))
            .When(_ => fixture.WhenAHandlerCommitsAnUnroutableEvent(id))
            .And(_ => fixture.WhenTheBindingIsRestoredAndTheOutboxDrained())
            .Then(_ => fixture.ThenEveryQueueReceivedOneCopy(id))
            .BDDfy();
    }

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
