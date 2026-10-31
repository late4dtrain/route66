using AutoFixture.Xunit2;
using Late4dTrain.Route66.Direct.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Direct.Tests;

public class DirectMessageContextTests
{
    [Theory]
    [AutoData]
    public void SendAsync_OutsideAnyHandler_GivesTheHandlerTheCommandInANewConversation(DirectMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheirContextAreRegistered())
            .When(_ => fixture.WhenSendingMakeDinnerTwice(FollowUp.None))
            .Then(_ => fixture.ThenEachCommandShouldStartItsOwnConversation())
            .And(_ => fixture.ThenNoScopeShouldBeLeftBehind())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_WithSeveralHandlers_GivesThemAllTheSameContext(DirectMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheirContextAreRegistered())
            .When(_ => fixture.WhenPublishingDinnerIsReady())
            .Then(_ => fixture.ThenBothEventHandlersShouldHaveSeenTheSameMessage())
            .And(_ => fixture.ThenNoScopeShouldBeLeftBehind())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_GivesTheHandlerAQueryContext(DirectMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheirContextAreRegistered())
            .When(_ => fixture.WhenQueryingGetDinner())
            .Then(_ => fixture.ThenTheQueryHandlerShouldHaveSeenTheQueryInANewConversation())
            .And(_ => fixture.ThenNoScopeShouldBeLeftBehind())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_ThroughTheHandlersContext_ContinuesTheCommandsConversation(DirectMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheirContextAreRegistered())
            .When(_ => fixture.WhenSendingMakeDinner(FollowUp.PublishThroughContext))
            .Then(_ => fixture.ThenTheEventShouldContinueTheCommandsConversation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void PublishAsync_ThroughAnInjectedRouter_ContinuesTheCommandsConversationWithoutAnyExplicitAction(DirectMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheirContextAreRegistered())
            .When(_ => fixture.WhenSendingMakeDinner(FollowUp.PublishThroughInjectedRouter))
            .Then(_ => fixture.ThenTheEventShouldContinueTheCommandsConversation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void QueryAsync_ThroughTheHandlersContext_ContinuesTheCommandsConversation(DirectMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheirContextAreRegistered())
            .When(_ => fixture.WhenSendingMakeDinner(FollowUp.QueryThroughContext))
            .Then(_ => fixture.ThenTheQueryShouldContinueTheCommandsConversation())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void SendAsync_InAConversationBegunAtAnEntryPoint_JoinsItWithoutACause(DirectMessageContextFixture fixture)
    {
        this.Given(_ => fixture.GivenHandlersThatRecordTheirContextAreRegistered())
            .When(_ => fixture.WhenSendingMakeDinnerInAConversationBegunAtAnEntryPoint())
            .Then(_ => fixture.ThenTheCommandShouldBeInThatConversationWithoutACause())
            .BDDfy();
    }
}
