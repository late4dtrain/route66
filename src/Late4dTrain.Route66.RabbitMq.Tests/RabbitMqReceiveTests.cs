using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.Recoverability;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqReceiveTests
{
    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public async Task Receive_WhenPublishingTheReplyFails_RequeuesOnlyIfTheQueryWasNotRejected(
        bool permanent, RabbitMqReceiveFixture fixture)
    {
        await fixture.DeliverQueryWithBrokenReplyConnectionAsync(permanent);
    }

    [Theory]
    [AutoData]
    public void TryRead_WhatTheSendingSideWrote_GetsTheSameCloudEventBack(RabbitMqReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenAMessageSentFromInsideAnotherHandler())
            .When(_ => fixture.WhenReadingItAsTheBrokerDeliversIt())
            .Then(_ => fixture.ThenTheEnvelopeShouldMatchTheOneThatWasSent())
            .BDDfy();
    }

    [Theory]
    [InlineAutoData(false, true)]
    [InlineAutoData(true, false)]
    public async Task Receive_WhenTheHandlerThrows_RejectsAndRequeuesOnlyRetryableFailures(
        bool permanent, bool requeue, RabbitMqReceiveFixture fixture)
    {
        fixture.GivenAMessageSentFromInsideAnotherHandler();
        await fixture.WhenDeliveringItToAFailingHandler(permanent);
        fixture.ThenEachAttemptShouldHaveTheIncomingId(1);
        fixture.ThenTheDeliveryShouldBeRejected(requeue);
    }

    [Theory]
    [AutoData]
    public async Task Recoverability_TransientFailureAcknowledgesOnlyTheOriginalDelivery(RabbitMqReceiveFixture fixture)
    {
        fixture.GivenAMessageSentFromInsideAnotherHandler();
        await fixture.WhenDeliveringWithRetriesAsync(failures: 2);

        fixture.ThenEachAttemptShouldHaveTheIncomingId(3);
        fixture.ThenTheDeliveryShouldBeAcknowledged();
    }

    [Theory]
    [InlineAutoData(RetryExhaustionAction.DeadLetter, false)]
    [InlineAutoData(RetryExhaustionAction.TransportDefault, true)]
    public async Task Recoverability_ExhaustionRejectsOnceWithTheConfiguredRequeueBehaviour(
        RetryExhaustionAction action, bool requeue, RabbitMqReceiveFixture fixture)
    {
        fixture.GivenAMessageSentFromInsideAnotherHandler();
        await fixture.WhenDeliveringWithRetriesAsync(failures: 3, onExhaustion: action);

        fixture.ThenEachAttemptShouldHaveTheIncomingId(3);
        fixture.ThenTheDeliveryShouldBeRejected(requeue);
    }

    [Theory]
    [AutoData]
    public async Task Recoverability_PermanentRejectionBypassesRetriesAndRequeue(RabbitMqReceiveFixture fixture)
    {
        fixture.GivenAMessageSentFromInsideAnotherHandler();
        await fixture.WhenDeliveringWithRetriesAsync(failures: 0, permanent: true, onExhaustion: RetryExhaustionAction.TransportDefault);

        fixture.ThenEachAttemptShouldHaveTheIncomingId(1);
        fixture.ThenTheDeliveryShouldBeRejected(requeue: false);
    }

    [Theory]
    [AutoData]
    public void Receive_WhenRoutesAreConfigured_RegistersAReceiveLoopPerQueueAndOneHostedService(RabbitMqReceiveFixture fixture)
    {
        this.Given(_ => fixture.GivenReceiveRoutesForTwoQueues())
            .When(_ => fixture.WhenBuildingTheServiceProvider())
            .Then(_ => fixture.ThenThereShouldBeTwoReceiveLoopsAndOneHostedService())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receive_WhenAReceivedCommandHasNoHandler_ThrowsAtRegistration(RabbitMqReceiveFixture fixture)
    {
        this.When(_ => fixture.WhenReceivingACommandThatHasNoHandler())
            .Then(_ => fixture.ThenRegistrationShouldFailBecauseTheCommandHasNoHandler())
            .BDDfy();
    }
}
