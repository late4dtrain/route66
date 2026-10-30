using AutoFixture.Xunit2;
using Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.AzureServiceBus.Tests;

public class ServiceBusLoggingTests
{
    [Theory]
    [AutoData]
    public void Transports_LogEachSendAndPublishAtDebug(ServiceBusLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenTransportsForAQueueAndATopic())
            .When(_ => fixture.WhenMakeDinnerIsSentAndDinnerIsReadyPublished())
            .Then(_ => fixture.ThenTheSendAndThePublishShouldBeLoggedAtDebugWithWhereTheyWent())
            .And(_ => fixture.ThenNoLogShouldContainTheMessagesContent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Transports_LogSchedulingAndCancelling(ServiceBusLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenTransportsForAQueueAndATopic())
            .When(_ => fixture.WhenMakeDinnerIsScheduledAndCancelledTwice())
            .Then(_ => fixture.ThenTheScheduleTheCancellationAndTheFailedCancellationShouldBeLogged())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedMessage_HandlerLogsCarryTheSendersConversation(ServiceBusLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue())
            .When(_ => fixture.WhenMakeDinnerSentFromAnotherApplicationsHandlerArrives())
            .Then(_ => fixture.ThenTheHandlersLogShouldCarryTheSendersConversation())
            .And(_ => fixture.ThenNoLogShouldContainTheMessagesContent())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ReceivedMessage_ThatCantBeHandled_IsLoggedAsAWarningWithTheReason(ServiceBusLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationThatReceivesMakeDinnerFromAQueue())
            .When(_ => fixture.WhenAMessageThatIsntACloudEventArrives())
            .Then(_ => fixture.ThenTheDeadLetteringShouldBeLoggedAsAWarningWithTheReason())
            .BDDfy();
    }
}
