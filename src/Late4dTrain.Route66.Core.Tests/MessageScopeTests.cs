using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class MessageScopeTests
{
    [Theory]
    [AutoData]
    public void BeginHandling_WhenNestedInsideAnotherScope_RestoresEachOuterScopeOnDispose(MessageScopeFixture fixture)
    {
        this.When(_ => fixture.WhenHandlingAMessageInsideTheHandlerOfAnother())
            .Then(_ => fixture.ThenTheInnerMessageShouldBeCurrentWhileItsHandlerRuns())
            .And(_ => fixture.ThenTheOuterMessageShouldBeCurrentAgainAfterwards())
            .And(_ => fixture.ThenNoScopeShouldBeCurrentOnceBothHandlersFinish())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void BeginConversation_AtAnEntryPoint_SetsTheCorrelationIdWithoutAHandledMessage(MessageScopeFixture fixture)
    {
        this.When(_ => fixture.WhenAConversationIsBegunAtAnEntryPoint())
            .Then(_ => fixture.ThenTheScopeShouldHaveTheCorrelationIdButNoMessageId())
            .BDDfy();
    }

    [Theory]
    [AutoData]
    public void BeginConversation_WhenTheCorrelationIdIsEmpty_Throws(MessageScopeFixture fixture)
    {
        this.When(_ => fixture.WhenAConversationIsBegunWithAnEmptyCorrelationId())
            .Then(_ => fixture.ThenBeginningShouldFailBecauseTheCorrelationIdIsEmpty())
            .BDDfy();
    }
}
