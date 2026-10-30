using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessSchedulingTests
{
    [Theory]
    [AutoData]
    public void ScheduleSendAsync_BeforeTheDeliveryTime_DoesNotRunTheHandler(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(9)))
            .Then(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_AtTheDeliveryTime_RunsTheHandlerOnceInItsOwnMessageContext(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheReminderShouldBeHandledOnceWithAMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheDeliveryTimeHasPassed_RunsTheHandlerStraightAway(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderForAMinuteAgo())
            .Then(_ => fixture.ThenTheReminderShouldBeHandledOnceWithAMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheDelayIsLongerThanOneTimerCanWait_DoesNotRunEarly(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromDays(75)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromDays(74)))
            .Then(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheDelayIsLongerThanOneTimerCanWait_RunsTheHandlerOnTime(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromDays(75)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromDays(40)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromDays(35)))
            .Then(_ => fixture.ThenTheReminderShouldBeHandledOnceWithAMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SchedulePublishAsync_AtTheDeliveryTime_RunsEveryEventHandler(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingDinnerIsReadyIn(TimeSpan.FromMinutes(5)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(5)))
            .Then(_ => fixture.ThenBothEventHandlersShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheHandlerThrows_LogsTheFailureInsteadOfThrowing(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingAFailingCommandIn(TimeSpan.FromMinutes(1)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(1)))
            .Then(_ => fixture.ThenTheFailureShouldBeLogged())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheApplicationShutsDownFirst_DropsTheMessageAndLogsIt(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheApplicationShutsDown())
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenNoHandlerShouldHaveRun())
            .And(_ => fixture.ThenTheDroppedMessageShouldBeLogged())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheDelayIsNegative_Throws(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderWithANegativeDelay())
            .Then(_ => fixture.ThenSchedulingShouldFailBecauseTheDelayIsNegative())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheCommandIsNotRouted_ThrowsRouteNotFound(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingACommandThatIsNotRouted())
            .Then(_ => fixture.ThenSchedulingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenScheduled_ReturnsTheDeliveryTimeAndAnIdToCancelWith(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheScheduledMessageShouldBeDueIn(TimeSpan.FromMinutes(10)))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_BeforeTheDeliveryTime_WithdrawsTheCommand(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheScheduledReminderIsCancelled())
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheCancellationsShouldHaveReturned(new[] { true }))
            .And(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WhenAlreadyCancelled_ReturnsFalse(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheScheduledReminderIsCancelled())
            .And(_ => fixture.AndTheScheduledReminderIsCancelled())
            .Then(_ => fixture.ThenTheCancellationsShouldHaveReturned(new[] { true, false }))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_AfterTheHandlerHasRun_ReturnsFalse(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheReminderHasBeenHandled())
            .And(_ => fixture.AndTheScheduledReminderIsCancelled())
            .Then(_ => fixture.ThenTheCancellationsShouldHaveReturned(new[] { false }))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WithAnotherMessageType_ReturnsFalseAndStillDelivers(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheScheduledReminderIsCancelledAsABurnDinnerCommand())
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheCancellationsShouldHaveReturned(new[] { false }))
            .And(_ => fixture.ThenTheReminderShouldBeHandledOnceWithAMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WhenTheIdIsUnknown_ReturnsFalse(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenCancellingAReminderThatWasNeverScheduled())
            .Then(_ => fixture.ThenTheCancellationsShouldHaveReturned(new[] { false }))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WhenTheIdIsMissing_Throws(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenCancellingAReminderWithoutAnId())
            .Then(_ => fixture.ThenCancellingShouldFailBecauseTheIdIsMissing())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledPublishAsync_BeforeTheDeliveryTime_WithdrawsTheEvent(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingDinnerIsReadyIn(TimeSpan.FromMinutes(5)))
            .And(_ => fixture.AndTheScheduledDinnerIsReadyIsCancelled())
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(5)))
            .Then(_ => fixture.ThenTheCancellationsShouldHaveReturned(new[] { true }))
            .And(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheApplicationShutsDown_CountsOnlyTheMessagesThatWereNotCancelledAsDropped(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheScheduledReminderIsCancelled())
            .And(_ => fixture.AndAnotherReminderIsScheduledIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheApplicationShutsDown())
            .Then(_ => fixture.ThenTheDroppedMessageShouldBeLogged())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenScheduledInAConversation_HandlesTheCommandInThatConversationLater(InProcessSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderInAConversation(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheReminderShouldBeHandledInTheConversationItWasScheduledFrom())
            .BDDfy();
    }
}
