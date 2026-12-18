using AutoFixture.Xunit2;
using Azure.Core.Amqp;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.Recoverability;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusReceiveTests
{
    [Theory]
    [InlineAutoData("messaging.client.consumed.messages", 0)]
    [InlineAutoData("route66.handler.duration", 0)]
    [InlineAutoData("route66.handler.retries", 1)]
    [InlineAutoData("route66.settlements", 0)]
    [InlineAutoData("messaging.process.duration", 0)]
    [InlineAutoData("route66.handler.duration", 3)]
    public void ThrowingListenerCannotChangeSettlement(string instrument, int failures, ServiceBusReceiveFixture fixture)
    {
        var metrics = new Diagnostics.Route66Metrics();
        using var meter = metrics.Meter;
        using var listener = new Testing.ThrowingMeterListener(metrics, instrument);
        this.Given(_ => fixture.GivenMetrics(metrics))
            .When(_ => fixture.WhenDeliveringWithRetriesAsync(failures, false, RetryExhaustionAction.DeadLetter))
            .Then(_ => fixture.ThenEachAttemptShouldHaveTheIncomingId(Math.Min(failures + 1, 3)))
            .And(_ => listener.ThenTheListenerRan())
            .BDDfy();
        fixture.ThenTheMessageShouldBe(failures == 3 ? "dead-lettered" : "completed");
    }

    [Theory]
    [InlineAutoData(AmqpMessageBodyType.Value)]
    [InlineAutoData(AmqpMessageBodyType.Sequence)]
    public void HandleAsync_UnsupportedAmqpBody_DeadLettersWithoutRetrying(AmqpMessageBodyType type, ServiceBusReceiveFixture fixture)
    {
        fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue();
        fixture.WhenAnUnsupportedBodyArrives(type);
        fixture.ThenTheMessageShouldBe("dead-lettered");
        fixture.ThenItShouldBeDeadLetteredBecause($"Unsupported AMQP body type {type}. Route66 expects Data.");
    }

    [Theory]
    [AutoData]
    public void HandleAsync_WhenAMessageSentByRoute66Arrives_RunsItsHandlerAndCompletesIt(ServiceBusReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue())
            .When(_ => fixture.WhenAMakeDinnerSentFromAnotherHandlerArrives())
            .Then(_ => fixture.ThenTheHandlerShouldHaveRunInTheSendersConversation())
            .And(_ => fixture.ThenTheMessageShouldBe("completed"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void HandleAsync_WhenTheHandlerThrows_AbandonsTheMessageForRedelivery(ServiceBusReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue())
            .When(_ => fixture.WhenAMakeDinnerItsHandlerRefusesArrives())
            .Then(_ => fixture.ThenTheMessageShouldBe("abandoned"))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public async Task Recoverability_TransientFailureCompletesTheOriginalDeliveryOnce(ServiceBusReceiveFixture fixture)
    {
        await fixture.WhenDeliveringWithRetriesAsync(failures: 1);

        fixture.ThenEachAttemptShouldHaveTheIncomingId(2);
        fixture.ThenTheMessageShouldBe("completed");
    }

    [Theory]
    [AutoData]
    public async Task Recoverability_ExhaustionDeadLettersOnceWithTheHandlerFailure(ServiceBusReceiveFixture fixture)
    {
        await fixture.WhenDeliveringWithRetriesAsync(failures: 3);

        fixture.ThenEachAttemptShouldHaveTheIncomingId(3);
        fixture.ThenTheMessageShouldBe("dead-lettered");
        fixture.ThenTheDeadLetterShouldIncludeTheFailure("The oven isn't hot yet.");
    }

    [Theory]
    [AutoData]
    public async Task Recoverability_TransportDefaultAbandonsOnlyAfterTheRetries(ServiceBusReceiveFixture fixture)
    {
        await fixture.WhenDeliveringWithRetriesAsync(failures: 3, onExhaustion: RetryExhaustionAction.TransportDefault);

        fixture.ThenEachAttemptShouldHaveTheIncomingId(3);
        fixture.ThenTheMessageShouldBe("abandoned");
    }

    [Theory]
    [AutoData]
    public async Task Recoverability_PermanentRejectionBypassesRetriesAndAbandonment(ServiceBusReceiveFixture fixture)
    {
        await fixture.WhenDeliveringWithRetriesAsync(failures: 0, permanent: true, onExhaustion: RetryExhaustionAction.TransportDefault);

        fixture.ThenEachAttemptShouldHaveTheIncomingId(1);
        fixture.ThenTheMessageShouldBe("dead-lettered");
        fixture.ThenItShouldBeDeadLetteredBecause("No dinner today.");
    }

    [Theory]
    [AutoData]
    public void HandleAsync_WhenTheHandlerThrowsDeadLetterMessageException_DeadLettersWithoutAbandoning(ServiceBusReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue())
            .When(_ => fixture.WhenAMakeDinnerItsHandlerPermanentlyRejectsArrives())
            .Then(_ => fixture.ThenTheMessageShouldBe("dead-lettered"))
            .And(_ => fixture.ThenItShouldBeDeadLetteredBecause("No dinner today."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void HandleAsync_WhenTheTypeIsNotReceivedHere_DeadLettersTheMessageWithTheReason(ServiceBusReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue())
            .When(_ => fixture.WhenACloudEventOfAnotherTypeArrives())
            .Then(_ => fixture.ThenTheMessageShouldBe("dead-lettered"))
            .And(_ => fixture.ThenItShouldBeDeadLetteredBecause("No message type is received here under the name \"com.late4dtrain.dinner.cancel.v1\"."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void HandleAsync_WhenTheMessageIsNotACloudEvent_DeadLettersIt(ServiceBusReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue())
            .When(_ => fixture.WhenAMessageWithoutCloudEventsPropertiesArrives())
            .Then(_ => fixture.ThenTheMessageShouldBe("dead-lettered"))
            .And(_ => fixture.ThenItShouldBeDeadLetteredBecause("The message has no CloudEvents type, so there's no way to tell what it is."))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_WhenRoutesAreConfigured_RegistersAReceiveLoopPerEntityAndOneHostedService(ServiceBusReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenReceiveRoutesForAQueueAndATopicSubscription())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenThereShouldBeTwoReceiveLoopsAndOneHostedService())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_WhenAReceivedCommandHasNoHandler_ThrowsAtRegistration(ServiceBusReceiveFixture fixture)
    {
        this.When(_ => fixture.WhenReceivingACommandThatHasNoHandler())
            .Then(_ => fixture.ThenRegistrationShouldFailBecauseTheCommandHasNoHandler())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void HandleAsync_WhenRememberingHandledMessages_CompletesARedeliveryWithoutRunningItsHandlerAgain(ServiceBusReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatRemembersHandledMessagesInAMemoryCache())
            .When(_ => fixture.WhenTheSameMakeDinnerArrivesTwice())
            .Then(_ => fixture.ThenItsHandlerShouldHaveRunOnceAndBothDeliveriesBeCompleted())
            .BDDfy();
    }
}
