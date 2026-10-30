using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusNamespaceTests
{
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
}
