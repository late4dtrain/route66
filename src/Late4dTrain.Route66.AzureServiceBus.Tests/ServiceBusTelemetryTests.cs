using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusTelemetryTests
{
    [Theory]
    [AutoData]
    public void Sending_IsAProducerSpanWhoseContextTheMessageCarries(ServiceBusTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenTransportsThatRecordTheirMetrics())
            .When(_ => fixture.WhenMakeDinnerIsSentAndScheduledWithinATrace())
            .Then(_ => fixture.ThenEachSendShouldBeAProducerSpanFollowingTheMessagingConventions())
            .And(_ => fixture.ThenTheSentMessageShouldCarryTheSendSpansTraceContext())
            .And(_ => fixture.ThenTheSendsShouldBeCountedAndTimedPerOperation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receiving_ContinuesTheSendersTrace(ServiceBusTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenTransportsThatRecordTheirMetrics())
            .And(_ => fixture.GivenAnApplicationThatReceivesFromAQueueAndASubscription())
            .When(_ => fixture.WhenDinnerIsReadyPublishedWithinATraceArrivesOnTheSubscription())
            .Then(_ => fixture.ThenTheProcessSpanShouldBeTheChildOfThePublishSpanForTheTopicAndSubscription())
            .And(_ => fixture.ThenTheProcessingShouldBeCountedAndTimedForTheSubscription())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receiving_InsideAnotherSpan_LinksToTheSendersSpan(ServiceBusTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenTransportsThatRecordTheirMetrics())
            .And(_ => fixture.GivenAnApplicationThatReceivesFromAQueueAndASubscription())
            .When(_ => fixture.WhenMakeDinnerSentWithinATraceArrivesInsideAnotherSpan())
            .Then(_ => fixture.ThenTheProcessSpanShouldBeTheAmbientSpansChildLinkedToTheSendSpan())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Receiving_AMessageThatCantBeHandled_IsAnErrorWithTheRejectedType(ServiceBusTelemetryFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesFromAQueueAndASubscription())
            .Then(_ => fixture.ThenTheRejectionShouldBeAnErrorOnTheProcessSpanAndTheMetric())
            .BDDfy();
    }
}
