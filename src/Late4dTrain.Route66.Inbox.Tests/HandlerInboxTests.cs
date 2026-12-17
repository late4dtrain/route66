using AutoFixture.Xunit2;
using Late4dTrain.Route66.Inbox.Tests.Fixtures;
using TestStack.BDDfy;
using static Late4dTrain.Route66.Inbox.Tests.Fixtures.HandlerInboxFixture;

namespace Late4dTrain.Route66.Inbox.Tests;

public class HandlerInboxTests
{
    [Theory]
    [InlineAutoData(Selection.None, 2, 2)]
    [InlineAutoData(Selection.Orders, 1, 2)]
    [InlineAutoData(Selection.Events, 2, 1)]
    [InlineAutoData(Selection.All, 1, 1)]
    public void OnlySelectedCommandsAndEvents_AreDeduplicated(Selection selection, int orders, int events, HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenTheSelectedContracts(selection))
            .When(_ => fixture.WhenTheCommandAndEventAreEachDeliveredTwice())
            .Then(_ => fixture.ThenTheCommandRan(orders))
            .And(_ => fixture.AndBothSubscribersRan(events))
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendsAndPublishesRunImmediately_EvenWhenTheParentReceiptRollsBack(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenTheOrderSendsInlineAndFailsOnce())
            .When(_ => fixture.WhenPlacingTheFailingOrder())
            .And(_ => fixture.AndRedeliveringTheOrderTwice())
            .Then(_ => fixture.ThenTheFailedAttemptAlreadySentItsMessages())
            .And(_ => fixture.AndOnlyTheSuccessfulAttemptIsRemembered())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void NestedDirectDeliveryCannotWaitOnItsOwnReceipt(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenANestedCommandReusesTheOrdersId())
            .When(_ => fixture.WhenPlacingTheFailingOrder())
            .And(_ => fixture.AndRedeliveringTwiceWithAHealthyHandler())
            .Then(_ => fixture.ThenTheNestedDeliveryWasRejectedWithoutWaiting())
            .And(_ => fixture.AndTheOrderRanTwice())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void AFailedSubscriber_ReleasesTheReceiptForTheWholeEvent(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenTheLastSubscriberFailsOnce())
            .When(_ => fixture.WhenPublishingAndRedeliveringTheEvent())
            .Then(_ => fixture.ThenTheWholeSubscriberListRunsAgainOnce())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ALocalRetry_GetsANewAttemptBeforeTheReceiptIsCommitted(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenAnOrderThatSucceedsOnItsFirstLocalRetry())
            .When(_ => fixture.WhenDeliveringTheOrderTwice())
            .Then(_ => fixture.ThenTheRetryUsedAFreshHandler())
            .And(_ => fixture.AndAllHandlersSawTheOriginalId())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void CancellationDuringHandling_DoesNotLeaveAReceipt(bool handlerObservesCancellation, HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenTheOrderCancelsDuringHandling(handlerObservesCancellation))
            .When(_ => fixture.WhenPlacingTheFailingOrder())
            .And(_ => fixture.AndRedeliveringTwiceWithAHealthyHandler())
            .Then(_ => fixture.ThenTheOrderWasCancelled())
            .And(_ => fixture.AndTheOrderRanTwice())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(true, true)]
    public void ConcurrentReplicas_RunTheWaitingDeliveryOnlyIfTheFirstRollsBack(bool broker, bool rollback, HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoReplicasAndABlockedOrder(broker, rollback))
            .When(_ => fixture.WhenTheReplicaCompetesForTheReceipt())
            .Then(_ => fixture.ThenTheReplicaWaitedForTheOriginal())
            .And(_ => fixture.AndTheReplicaRanOnlyAfterRollback(rollback))
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancellingAWaitingDuplicate_CannotRemoveTheActiveReservation(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenABlockedOrder())
            .When(_ => fixture.WhenCancellingAWaitingDuplicate())
            .Then(_ => fixture.ThenOnlyTheWaitingDeliveryWasCancelled())
            .And(_ => fixture.AndTheOriginalReceiptStillSuppressesRedelivery())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receipts_DistinguishApplicationProducerAndDirectDeliveryWithoutACache(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoOrderReplicasAndBillingShareOneStore())
            .When(_ => fixture.WhenEachReceivesTheSameIdDirectlyAndFromTwoProducers())
            .Then(_ => fixture.ThenTheCommandRan(6))
            .And(_ => fixture.AndAllHandlersSawTheOriginalId())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void StaleCacheEntries_OnlySuppressCommandsOutsideTheInbox(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenOnlyOrdersUseTheInboxAndTheCacheAlwaysHits())
            .When(_ => fixture.WhenReceivingAnOrderTwiceAndAgainAfterExpiry())
            .And(_ => fixture.AndReceivingAnUnselectedCommand())
            .Then(_ => fixture.ThenTheOrderUsedOnlyTheInbox())
            .And(_ => fixture.AndTheCacheSkippedOnlyTheUnselectedCommand())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Queries_ReusingAnIdAreAnsweredOnEveryDirectAndBrokerDelivery(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenAllCommandsAndEventsUseTheInbox())
            .When(_ => fixture.WhenRepeatingAQueryOverDirectAndTheBroker())
            .Then(_ => fixture.ThenBothDirectQueriesReturnedFreshAnswers())
            .And(_ => fixture.AndBothBrokerRepliesCorrelateToTheQuery())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void InMemoryLookup_SeesOnlyCommittedReceiptsAndDoesNotRefreshRetention(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenAnEmptyInMemoryStore())
            .When(_ => fixture.WhenLookingUpTheReceiptBeforeDuringAndAfterCommit())
            .And(_ => fixture.AndPurgingAtTheRetentionLimit())
            .Then(_ => fixture.ThenOnlyTheExactCommittedReceiptWasVisible())
            .And(_ => fixture.AndTheReadsDidNotExtendRetention())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Purge_RespectsTheApplicationRetentionAndBatchSize(HandlerInboxFixture fixture)
    {
        this.Given(_ => fixture.GivenTwoOrdersAndABillingReceipt())
            .When(_ => fixture.WhenPurgingOneOrderAtATimeAfterExpiry())
            .And(_ => fixture.AndRedeliveringRecentForeignAndExpiredOrders())
            .Then(_ => fixture.ThenOnlyTheExpiredOrdersWerePurged())
            .And(_ => fixture.AndOnlyAnExpiredOrderRanAgain())
            .TearDownWith(_ => fixture.DisposeProvidersAsync())
            .BDDfy();
    }
}
