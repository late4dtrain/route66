using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqReceiveTests
{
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
