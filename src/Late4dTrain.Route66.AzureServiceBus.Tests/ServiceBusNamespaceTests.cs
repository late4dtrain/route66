using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

[Trait("Category", "Integration")]
public class ServiceBusNamespaceTests
{
    [ServiceBusNamespaceTheory]
    [AutoData]
    public void BatchedCommandsReachTheirQueueWithTheirOriginalIds(ServiceBusNamespaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueueWithAManualReceiver())
            .When(_ => fixture.WhenSendingAndReceivingABatchAsync())
            .Then(_ => fixture.ThenEachCommandShouldBeHandledWithItsOriginalId())
            .BDDfy();
    }

    [ServiceBusNamespaceTheory]
    [AutoData]
    public void ExpiredLock_FailsCompletionAfterTheCallbackReturns(ServiceBusNamespaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAQueueWithAManualReceiver(true))
            .When(_ => fixture.WhenProcessingTheFirstDeliveryAfterItsLockExpires())
            .Then(_ => fixture.ThenCompletionShouldHaveFailedWithLockLoss())
            .BDDfy();
    }

    [ServiceBusNamespaceTheory]
    [AutoData]
    public void EnsureCreated_CreatesEntitiesThatCarryTheApplicationsMessages_AndFiltersTheSubscriptionByType(ServiceBusNamespaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatCreatesItsQueueTopicAndSubscriptionAndReceivesOnlyDinnerIsReadyFromTheTopic())
            .When(_ => fixture.WhenTheApplicationStarts())
            .And(_ => fixture.WhenItSendsMakeDinnerAndPublishesDinnerCancelledThenDinnerIsReady())
            .Then(_ => fixture.ThenTheSubscriptionShouldSelectOnlyDinnerIsReady())
            .And(_ => fixture.ThenTheCommandAndTheReceivedEventShouldBeHandled())
            .And(_ => fixture.ThenDinnerCancelledShouldNeverHaveReachedTheSubscription())
            .BDDfy();
    }

    [ServiceBusNamespaceTheory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void Query_ToAnotherApplication_IsAnsweredOnTheAskersSessionOfItsAnswerQueue(bool restricted, ServiceBusQueryNamespaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueueItCreates(restricted))
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesItWithAnAnswerQueueItCreates())
            .When(_ => fixture.WhenTheFrontOfHouseAsksForTwoDinnersOneAfterTheOther())
            .Then(_ => fixture.ThenItShouldGetBothDinners())
            .And(_ => fixture.ThenTheAnswerQueueShouldRequireSessions())
            .BDDfy();
    }

    [ServiceBusNamespaceTheory]
    [AutoData]
    public void Query_WhoseHandlerThrows_FailsWithQueryFailedException(ServiceBusQueryNamespaceFixture fixture)
    {
        this.Given(_ => fixture.GivenAKitchenThatAnswersGetDinnerFromAQueueItCreates())
            .And(_ => fixture.GivenAFrontOfHouseThatQueriesItWithAnAnswerQueueItCreates())
            .When(_ => fixture.WhenTheFrontOfHouseAsksWhileTheKitchenIsClosed())
            .Then(_ => fixture.ThenItShouldFailWithTheKitchensError())
            .BDDfy();
    }
}
