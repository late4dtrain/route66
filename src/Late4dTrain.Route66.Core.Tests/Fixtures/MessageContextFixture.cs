using FluentAssertions;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class MessageContextFixture
{
    private string? _currentWhileInnerHandlerRuns;
    private string? _currentAfterInnerHandler;
    private MessageContext? _currentAfterOuterHandler;

    public void WhenHandlingAMessageInsideTheHandlerOfAnother()
    {
        using (MessageContext.Begin("outer"))
        {
            using (MessageContext.Begin("inner"))
            {
                _currentWhileInnerHandlerRuns = MessageContext.Current?.MessageId;
            }

            _currentAfterInnerHandler = MessageContext.Current?.MessageId;
        }

        _currentAfterOuterHandler = MessageContext.Current;
    }

    public void ThenTheInnerMessageShouldBeCurrentWhileItsHandlerRuns()
    {
        _currentWhileInnerHandlerRuns.Should().Be("inner");
    }

    public void ThenTheOuterMessageShouldBeCurrentAgainAfterwards()
    {
        _currentAfterInnerHandler.Should().Be("outer");
    }

    public void ThenNoMessageShouldBeCurrentOnceBothHandlersFinish()
    {
        _currentAfterOuterHandler.Should().BeNull();
    }
}
