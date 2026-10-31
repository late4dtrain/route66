using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectLoggingTests
{
    [Theory]
    [AutoData]
    public void HandlerLogs_CarryTheHandledMessagesIdsAsAScope(DirectLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsSentInAConversation())
            .Then(_ => fixture.ThenTheCommandHandlersLogShouldCarryTheCommandsIdsAsAScope())
            .And(_ => fixture.ThenTheEventHandlersLogShouldCarryTheEventsIdsInsideTheCommandsScope())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void HandlerRunner_LogsHandlingAndHandledAtDebug(DirectLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsSentInAConversation())
            .Then(_ => fixture.ThenRoute66ShouldLogHandlingAndHandledAtDebugForEachMessage())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void DirectScheduler_LogsSchedulingAndCancelling(DirectLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsScheduledAndCancelled())
            .Then(_ => fixture.ThenTheSchedulerShouldLogTheScheduleAndTheCancellation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void Logs_NeverContainTheMessagesContent(DirectLoggingFixture fixture)
    {
        this.Given(_ => fixture.GivenAnApplicationWhoseHandlersLog())
            .When(_ => fixture.WhenMakeDinnerIsSentInAConversation())
            .And(_ => fixture.WhenMakeDinnerIsScheduledAndCancelled())
            .Then(_ => fixture.ThenNoLogShouldContainTheMessagesContent())
            .BDDfy();
    }
}
