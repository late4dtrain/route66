using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqLoggingBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public void SendingAndReceiving_IsLoggedFromQueueCreationToStopping(RabbitMqLoggingBrokerFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatCreatesItsQueueAndSendsAndReceivesMakeDinner())
            .When(_ => fixture.WhenItStartsSendsMakeDinnerAndStopsOnceItIsHandled())
            .Then(_ => fixture.ThenRoute66ShouldLogTheQueueTheReceivingTheSendAndTheHandling())
            .And(_ => fixture.ThenTheHandlersLogShouldCarryTheReceivedMessagesId())
            .BDDfy();
    }
}
