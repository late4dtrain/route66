using AutoFixture.Xunit2;
using Late4dTrain.Route66.InProcess.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.InProcess.Tests;

public class InProcessMessageContextTests
{
    [Theory]
    [AutoData]
    public void SendAsync_WhileTheHandlerRuns_MakesTheCommandTheCurrentMessage(InProcessMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheCurrentMessageAreRegistered())
            .When(_ => fixture.WhenSendingMakeDinnerTwice())
            .Then(_ => fixture.ThenEachDispatchShouldHaveHadItsOwnMessageId())
            .And(_ => fixture.ThenNoMessageShouldBeCurrentAfterDispatch())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WhileTheHandlersRun_GivesThemAllTheSameCurrentMessage(InProcessMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheCurrentMessageAreRegistered())
            .When(_ => fixture.WhenPublishingDinnerIsReady())
            .Then(_ => fixture.ThenBothEventHandlersShouldHaveSeenTheSameMessageId())
            .And(_ => fixture.ThenNoMessageShouldBeCurrentAfterDispatch())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_WhileTheHandlerRuns_MakesTheQueryTheCurrentMessage(InProcessMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheCurrentMessageAreRegistered())
            .When(_ => fixture.WhenQueryingGetDinner())
            .Then(_ => fixture.ThenTheQueryHandlerShouldHaveSeenAMessageId())
            .And(_ => fixture.ThenNoMessageShouldBeCurrentAfterDispatch())
            .BDDfy();
    }
}
