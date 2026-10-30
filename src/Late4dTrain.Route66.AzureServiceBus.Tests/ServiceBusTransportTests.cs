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
    public void Create_WhenSentWhileHandlingAnotherMessage_ContinuesItsConversation(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenMakeDinnerCommand())
            .When(_ => fixture.WhenCreatingTheServiceBusMessageWhileHandlingAnotherMessage())
            .Then(_ => fixture.ThenItShouldContinueTheHandledMessagesConversation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenACommandIsScheduled_SchedulesTheCloudEventWithServiceBus(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenATransportForMakeDinnerThatRecordsWhatItSends())
            .When(_ => fixture.WhenSchedulingMakeDinnerForTomorrowEvening())
            .Then(_ => fixture.ThenServiceBusShouldHaveBeenAskedToEnqueueItAtThatTime())
            .And(_ => fixture.ThenTheScheduledMessageIdShouldBeItsSequenceNumber())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SchedulePublishAsync_WhenAnEventIsScheduled_SchedulesTheCloudEventWithServiceBus(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenATransportForDinnerIsReadyThatRecordsWhatItSends())
            .When(_ => fixture.WhenSchedulingDinnerIsReadyForTomorrowEvening())
            .Then(_ => fixture.ThenServiceBusShouldHaveBeenAskedToEnqueueItAtThatTime())
            .And(_ => fixture.ThenTheScheduledMessageIdShouldBeItsSequenceNumber())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WhileServiceBusStillHoldsTheCommand_CancelsItBySequenceNumber(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenATransportForMakeDinnerThatRecordsWhatItSends())
            .When(_ => fixture.WhenSchedulingMakeDinnerForTomorrowEvening())
            .And(_ => fixture.AndTheScheduledCommandIsCancelled())
            .Then(_ => fixture.ThenCancellingShouldHaveReturned(true))
            .And(_ => fixture.ThenServiceBusShouldHaveBeenAskedToCancelItsSequenceNumber())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledPublishAsync_WhileServiceBusStillHoldsTheEvent_CancelsItBySequenceNumber(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenATransportForDinnerIsReadyThatRecordsWhatItSends())
            .When(_ => fixture.WhenSchedulingDinnerIsReadyForTomorrowEvening())
            .And(_ => fixture.AndTheScheduledEventIsCancelled())
            .Then(_ => fixture.ThenCancellingShouldHaveReturned(true))
            .And(_ => fixture.ThenServiceBusShouldHaveBeenAskedToCancelItsSequenceNumber())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WhenServiceBusNoLongerHoldsTheCommand_ReturnsFalse(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenATransportForMakeDinnerThatRecordsWhatItSends())
            .When(_ => fixture.WhenSchedulingMakeDinnerForTomorrowEvening())
            .And(_ => fixture.AndServiceBusHasAlreadyEnqueuedIt())
            .And(_ => fixture.AndTheScheduledCommandIsCancelled())
            .Then(_ => fixture.ThenCancellingShouldHaveReturned(false))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WhenTheIdIsNotASequenceNumber_ReturnsFalseWithoutAskingServiceBus(ServiceBusTransportFixture fixture)
    {
        this.Given(_ => fixture.GivenATransportForMakeDinnerThatRecordsWhatItSends())
            .When(_ => fixture.WhenCancellingAScheduledCommandWithAnIdFromAnotherTransport())
            .Then(_ => fixture.ThenCancellingShouldHaveReturned(false))
            .And(_ => fixture.ThenServiceBusShouldNotHaveBeenAskedToCancelAnything())
            .BDDfy();
    }
}
