using AutoFixture.Xunit2;
using Late4dTrain.Route66.Core.Tests.Fixtures;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Core.Tests;

public class MessageContextTests
{
    [Theory]
    [AutoData]
    public void Begin_WhenNestedInsideAnotherContext_RestoresEachOuterContextOnDispose(MessageContextFixture fixture)
    {
        this.When(_ => fixture.WhenHandlingAMessageInsideTheHandlerOfAnother())
            .Then(_ => fixture.ThenTheInnerMessageShouldBeCurrentWhileItsHandlerRuns())
            .And(_ => fixture.ThenTheOuterMessageShouldBeCurrentAgainAfterwards())
            .And(_ => fixture.ThenNoMessageShouldBeCurrentOnceBothHandlersFinish())
            .BDDfy();
    }
}
