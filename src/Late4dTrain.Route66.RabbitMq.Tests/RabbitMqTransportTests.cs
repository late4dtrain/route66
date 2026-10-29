using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqTransportTests
{
    [Theory]
    [AutoData]
    public void SendAsync_WhenASerializerIsConfigured_SerializesTheCommandWithIt(RabbitMqTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenRabbitMqRoutesUseAnInterceptingSerializer())
            .When(_ => fixture.WhenSendingMakeDinnerCommand())
            .Then(_ => fixture.ThenTheConfiguredSerializerShouldReceiveTheCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenASerializerIsConfigured_SerializesTheEventWithIt(RabbitMqTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenRabbitMqRoutesUseAnInterceptingSerializer())
            .When(_ => fixture.WhenPublishingDinnerIsReadyEvent())
            .Then(_ => fixture.ThenTheConfiguredSerializerShouldReceiveTheEvent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CreateProperties_WhenBuildingARabbitMqMessage_SetsTheCorrelationIdPersistenceAndMessageTypeHeader(RabbitMqTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerCommand())
            .When(_ => fixture.WhenCreatingTheRabbitMqMessage())
            .Then(_ => fixture.ThenTheMessageShouldCarryTheCommandItsCorrelationIdAndItsType())
            .BDDfy();
    }
}
