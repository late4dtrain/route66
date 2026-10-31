using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectSchedulingTests
{
    [Theory]
    [AutoData]
    public void SendAsyncAndScheduleSendAsync_UseTheSameSendRoute(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSendingSendReminderImmediately())
            .And(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(5)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(5)))
            .Then(_ => fixture.ThenTheReminderShouldBeHandledTwice())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsyncAndSchedulePublishAsync_UseTheSamePublishRoute(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenPublishingDinnerIsReadyImmediately())
            .And(_ => fixture.WhenSchedulingDinnerIsReadyIn(TimeSpan.FromMinutes(5)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(5)))
            .Then(_ => fixture.ThenBothEventHandlersShouldHaveRunTwice())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_BeforeTheDeliveryTime_DoesNotRunTheHandler(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(9)))
            .Then(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_AtTheDeliveryTime_RunsTheHandlerOnceInItsOwnMessageContext(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheReminderShouldBeHandledOnceWithAMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheDeliveryTimeHasPassed_RunsTheHandlerStraightAway(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderForAMinuteAgo())
            .Then(_ => fixture.ThenTheReminderShouldBeHandledOnceWithAMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheDelayIsLongerThanOneTimerCanWait_DoesNotRunEarly(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromDays(75)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromDays(74)))
            .Then(_ => fixture.ThenNoHandlerShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheDelayIsLongerThanOneTimerCanWait_RunsTheHandlerOnTime(DirectSchedulingFixture fixture)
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
    public void SchedulePublishAsync_AtTheDeliveryTime_RunsEveryEventHandler(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingDinnerIsReadyIn(TimeSpan.FromMinutes(5)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(5)))
            .Then(_ => fixture.ThenBothEventHandlersShouldHaveRun())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheHandlerThrows_LogsTheFailureInsteadOfThrowing(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingAFailingCommandIn(TimeSpan.FromMinutes(1)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(1)))
            .Then(_ => fixture.ThenTheFailureShouldBeLogged())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheApplicationShutsDownFirst_DropsTheMessageAndLogsIt(DirectSchedulingFixture fixture)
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
    public void ScheduleSendAsync_WhenTheDelayIsNegative_Throws(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderWithANegativeDelay())
            .Then(_ => fixture.ThenSchedulingShouldFailBecauseTheDelayIsNegative())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenTheCommandIsNotRouted_ThrowsRouteNotFound(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingACommandThatIsNotRouted())
            .Then(_ => fixture.ThenSchedulingShouldFailWithRouteNotFound())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void ScheduleSendAsync_WhenScheduled_ReturnsTheDeliveryTimeAndAnIdToCancelWith(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderIn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheScheduledMessageShouldBeDueIn(TimeSpan.FromMinutes(10)))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_BeforeTheDeliveryTime_WithdrawsTheCommand(DirectSchedulingFixture fixture)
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
    public void CancelScheduledSendAsync_WhenAlreadyCancelled_ReturnsFalse(DirectSchedulingFixture fixture)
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
    public void CancelScheduledSendAsync_AfterTheHandlerHasRun_ReturnsFalse(DirectSchedulingFixture fixture)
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
    public void CancelScheduledSendAsync_WithAnotherMessageType_ReturnsFalseAndStillDelivers(DirectSchedulingFixture fixture)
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
    public void CancelScheduledSendAsync_WhenTheIdIsUnknown_ReturnsFalse(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenCancellingAReminderThatWasNeverScheduled())
            .Then(_ => fixture.ThenTheCancellationsShouldHaveReturned(new[] { false }))
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledSendAsync_WhenTheIdIsMissing_Throws(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenCancellingAReminderWithoutAnId())
            .Then(_ => fixture.ThenCancellingShouldFailBecauseTheIdIsMissing())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void CancelScheduledPublishAsync_BeforeTheDeliveryTime_WithdrawsTheEvent(DirectSchedulingFixture fixture)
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
    public void ScheduleSendAsync_WhenTheApplicationShutsDown_CountsOnlyTheMessagesThatWereNotCancelledAsDropped(DirectSchedulingFixture fixture)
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
    public void ScheduleSendAsync_WhenScheduledInAConversation_HandlesTheCommandInThatConversationLater(DirectSchedulingFixture fixture)
    {
        this.Given(_ => fixture.GivenScheduledHandlersAreRegisteredWithAControllableClock())
            .When(_ => fixture.WhenSchedulingSendReminderInAConversation(TimeSpan.FromMinutes(10)))
            .And(_ => fixture.AndTheClockMovesOn(TimeSpan.FromMinutes(10)))
            .Then(_ => fixture.ThenTheReminderShouldBeHandledInTheConversationItWasScheduledFrom())
            .BDDfy();
    }
}
