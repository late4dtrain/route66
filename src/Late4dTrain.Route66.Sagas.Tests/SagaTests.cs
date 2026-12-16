using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class SagaTests
{
    [Theory]
    [AutoData]
    public void StartsWith_WhenNoSagaIsRunningForTheKey_BeginsOneAndStoresItsState(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .Then(_ => fixture.ThenTheStoredStateShouldBe(total: 42m, status: "awaiting payment"))
            .And(_ => fixture.ThenTheStepShouldHaveSeenANewSaga())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenTheSagaIsRunning_LoadsItsStateAndSavesTheChanges(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndTheOrderIsCancelled())
            .Then(_ => fixture.ThenTheStoredStateShouldBe(total: 42m, status: "cancelled"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EndsWith_AutomaticallyFinishesAfterTheHandlerAndSendsItsLastEvent(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndPaymentIsReceived())
            .Then(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .And(_ => fixture.ThenOrderConfirmedShouldHaveGoneOutOnlyOnceStoredWithTheFinishedSaga())
            .And(_ => fixture.ThenOrderConfirmedShouldContinueThePaymentsConversation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelsWith_WhenTheHandlerReturns_ClearsTheSagaStateAndPublishesItsEvent(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.WhenAnOrderIsAbandoned())
            .Then(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .And(_ => fixture.ThenOrderCancelledShouldHaveBeenPublishedOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelsWith_WhenSendingFails_RetriesTheFinalEventAndIgnoresLatePayment(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWhereOrderCancelledFailsTheFirstTime())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.WhenAnOrderIsAbandoned())
            .And(_ => fixture.AndPaymentIsReceived())
            .Then(_ => fixture.ThenOrderCancelledShouldHaveGoneOutOnTheRetryUnderItsOriginalMessageId())
            .And(_ => fixture.ThenTheEventsShouldHaveGoneOutInOrder("OrderCancelled"))
            .And(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Cancel_DuringStartWithoutOutgoingMessages_StoresNothing(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(-1m))
            .Then(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .And(_ => fixture.ThenNothingShouldHaveBeenPublished())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Cancel_DuringAContinuation_DeletesTheSagaAndIgnoresLatePayment(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndThePaymentDeadlinePasses())
            .And(_ => fixture.AndPaymentIsReceived())
            .Then(_ => fixture.ThenNothingShouldHaveBeenPublished())
            .And(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelsWith_WhenDeliveryFails_KeepsTheEventWithoutLiveState(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWhereOrderCancelledFailsTheFirstTime())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.WhenAnOrderIsAbandoned())
            .Then(_ => fixture.ThenOnlyTheFinalCancellationEventShouldRemainPending())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelsWith_WhenTheResenderDeliversTheLastEvent_DeletesTheRecord(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWhereOrderCancelledFailsTheFirstTime())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.WhenAnOrderIsAbandoned())
            .And(_ => fixture.AndTheResenderRuns())
            .Then(_ => fixture.ThenOrderCancelledShouldHaveGoneOutOnTheRetryUnderItsOriginalMessageId())
            .And(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void EndsWith_WhenNoSagaIsRunningForTheKey_IgnoresTheMessage(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenPaymentIsReceivedForAnOrderThatWasNeverPlaced())
            .Then(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .And(_ => fixture.ThenNoStepShouldHaveRun())
            .And(_ => fixture.ThenNothingShouldHaveBeenPublished())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenAnotherMessageSavesFirst_RunsTheStepAgainOnTheNewerStateAndPublishesOnce(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWithAStoreWhereAnotherMessageWinsTheFirstSave())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndTheOrderIsCancelled())
            .Then(_ => fixture.ThenTheCancelStepShouldHaveRun(times: 2))
            .And(_ => fixture.ThenTheStoredStateShouldKeepBothChanges())
            .And(_ => fixture.ThenOrderCancelledShouldHaveBeenPublishedOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void StartsWith_WhenAnotherMessageStartsTheSameSagaFirst_ContinuesTheSagaItStarted(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWithAStoreWhereAnotherMessageStartsItFirst())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .Then(_ => fixture.ThenThePlaceOrderStepShouldHaveSeenANewSagaThenAnExistingOne())
            .And(_ => fixture.ThenTheStoredStateShouldBe(total: 42m, status: "awaiting payment"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Finish_InTheStepThatStartsTheSaga_StoresNothing(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAFreeOrderIsPlaced())
            .Then(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .And(_ => fixture.ThenOrderConfirmedShouldHaveBeenPublished())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenSendingFailsAfterTheStepIsSaved_SucceedsAndKeepsTheEventWithTheSaga(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWhereOrderCancelledFailsTheFirstTime())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndTheOrderIsCancelled())
            .Then(_ => fixture.ThenTheSagaShouldBeCancelledWithOrderCancelledStillUnsent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Resender_SendsAStepsUnsentEventLaterUnderItsOriginalMessageId(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWhereOrderCancelledFailsTheFirstTime())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndTheOrderIsCancelled())
            .And(_ => fixture.AndTheResenderRuns())
            .Then(_ => fixture.ThenOrderCancelledShouldHaveGoneOutOnTheRetryUnderItsOriginalMessageId())
            .And(_ => fixture.ThenTheSagaShouldHaveNothingLeftToSend())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenAnEarlierStepLeftAnEventUnsent_SendsItBeforeRunningTheNextStep(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaWhereOrderCancelledFailsTheFirstTime())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndTheOrderIsCancelled())
            .And(_ => fixture.AndPaymentIsReceived())
            .Then(_ => fixture.ThenTheEventsShouldHaveGoneOutInOrder("OrderCancelled", "OrderConfirmed"))
            .And(_ => fixture.ThenTheSagaShouldNoLongerBeStored())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ContinuesWith_WhenTheSameMessageIsDeliveredTwice_RunsTheStepOnce(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndCancelOrderIsDeliveredTwice())
            .Then(_ => fixture.ThenTheCancelStepShouldHaveRun(times: 1))
            .And(_ => fixture.ThenOrderCancelledShouldHaveBeenPublishedOnce())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void StartsWith_WhenTheStartingMessageIsDeliveredTwice_StartsTheSagaOnce(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenOrderPlacedIsDeliveredTwice())
            .Then(_ => fixture.ThenTheStepShouldHaveSeenANewSaga())
            .And(_ => fixture.ThenTheStoredStateShouldBe(total: 42m, status: "awaiting payment"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void StartsWith_WhenDifferentProducersReuseAnId_HandlesEachProducersMessageOnce(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSaga())
            .When(_ => fixture.WhenTwoProducersEachDeliverTheSameIdTwice())
            .Then(_ => fixture.ThenThePlaceOrderStepShouldHaveSeenANewSagaThenAnExistingOne())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void HandledMessageIdsToKeep_ForgetsOlderMessages_SoOneDeliveredAgainLaterRunsAgain(SagaFixture fixture)
    {
        this.Given(_ => fixture.GivenTheCheckoutSagaRememberingOnlyTheLastTwoMessages())
            .When(_ => fixture.WhenAnOrderIsPlacedFor(42m))
            .And(_ => fixture.AndCancelOrderIsDeliveredWithId("first"))
            .And(_ => fixture.AndCancelOrderIsDeliveredWithId("second"))
            .And(_ => fixture.AndCancelOrderIsDeliveredWithId("third"))
            .And(_ => fixture.AndCancelOrderIsDeliveredWithId("second"))
            .And(_ => fixture.AndCancelOrderIsDeliveredWithId("first"))
            .Then(_ => fixture.ThenTheCancelStepShouldHaveRun(times: 4))
            .BDDfy();
    }
}
