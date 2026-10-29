using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusTransportTests
{
    [Theory]
    [AutoData]
    public void SendAsync_WhenASerializerIsConfigured_SerializesTheCommandWithIt(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenServiceBusRoutesUseAnInterceptingSerializer())
            .When(_ => fixture.WhenSendingMakeDinnerCommand())
            .Then(_ => fixture.ThenTheConfiguredSerializerShouldReceiveTheCommand())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhenASerializerIsConfigured_SerializesTheEventWithIt(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenServiceBusRoutesUseAnInterceptingSerializer())
            .When(_ => fixture.WhenPublishingDinnerIsReadyEvent())
            .Then(_ => fixture.ThenTheConfiguredSerializerShouldReceiveTheEvent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Create_WhenBuildingAServiceBusMessage_WritesTheEnvelopeAsACloudEventInBinaryMode(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerCommand())
            .When(_ => fixture.WhenCreatingTheServiceBusMessage())
            .Then(_ => fixture.ThenTheBodyShouldBeTheCommandAndTheContentTypeItsMediaType())
            .And(_ => fixture.ThenTheCloudEventAttributesShouldBePrefixedApplicationProperties())
            .And(_ => fixture.ThenTheMessageIdAndCorrelationIdShouldMatchTheEnvelope())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Create_WhenSentWhileHandlingAnotherMessage_WritesTheCausationId(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerCommand())
            .When(_ => fixture.WhenCreatingTheServiceBusMessageWhileHandlingAnotherMessage())
            .Then(_ => fixture.ThenTheCausationIdShouldBeTheHandledMessageId())
            .BDDfy();
    }
}
