using AutoFixture.Xunit2;
using Azure.Core.Amqp;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using Late4dTrain.Route66.Recoverability;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusReceiveTests
{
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
