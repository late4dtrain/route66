using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessLoggingTests
{
    [Theory]
    [AutoData]
    public void HandlerLogs_CarryTheHandledMessagesIdsAsAScope(InProcessLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsSentInAConversation())
            .Then(_ => fixture.ThenTheCommandHandlersLogShouldCarryTheCommandsIdsAsAScope())
            .And(_ => fixture.ThenTheEventHandlersLogShouldCarryTheEventsIdsInsideTheCommandsScope())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void HandlerRunner_LogsHandlingAndHandledAtDebug(InProcessLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsSentInAConversation())
            .Then(_ => fixture.ThenRoute66ShouldLogHandlingAndHandledAtDebugForEachMessage())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void InProcessScheduler_LogsSchedulingAndCancelling(InProcessLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsScheduledAndCancelled())
            .Then(_ => fixture.ThenTheSchedulerShouldLogTheScheduleAndTheCancellation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Logs_NeverContainTheMessagesContent(InProcessLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsSentInAConversation())
            .And(_ => fixture.WhenMakeDinnerIsScheduledAndCancelled())
            .Then(_ => fixture.ThenNoLogShouldContainTheMessagesContent())
            .BDDfy();
    }
}
