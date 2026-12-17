using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

[Trait("Category", "Integration")]
public class RabbitMqProducerBrokerTests
{
    [RabbitMqBrokerTheory]
    [AutoData]
    public async Task ConfirmationBeforeCheckpoint_ReplaysTheSameIdAndProtectsTheConsumer(Guid orderId)
    {
        await using var fixture = new RabbitMqProducerFixture();
        this.Given(_ => fixture.GivenAnExchangeWithAnAuditQueueAndAConsumerQueue())
            .When(_ => fixture.WhenTheProducerStopsAfterConfirmationBeforeCheckpoint(orderId))
            .And(_ => fixture.WhenAnotherReplicaReclaimsTheExpiredLease())
            .Then(_ => fixture.ThenBothBrokerCopiesCarryTheCommittedMessageId())
            .And(_ => fixture.AndTheConsumerAcknowledgesBothCopiesButProcessesTheOrderOnce(orderId))
            .BDDfy();
    }
}
