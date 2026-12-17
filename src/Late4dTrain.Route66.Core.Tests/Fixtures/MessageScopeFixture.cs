using Late4dTrain.Route66.Messaging;
using Shouldly;

namespace Late4dTrain.Route66.Core.Tests.Fixtures;

public class MessageScopeFixture
{
    private string? _currentWhileInnerHandlerRuns;
    private string? _currentAfterInnerHandler;
    private MessageScope? _currentAfterOuterHandler;
    private MessageScope? _currentInConversation;
    private Action? _beginAction;

    public void WhenHandlingAMessageInsideTheHandlerOfAnother()
    {
        using (MessageScope.BeginHandling(new MessageMetadata("outer", "conversation", null)))
        {
            using (MessageScope.BeginHandling(new MessageMetadata("inner", "conversation", "outer")))
            {
                _currentWhileInnerHandlerRuns = MessageScope.Current?.MessageId;
            }

            _currentAfterInnerHandler = MessageScope.Current?.MessageId;
        }

        _currentAfterOuterHandler = MessageScope.Current;
    }

    public void WhenAConversationIsBegunAtAnEntryPoint()
    {
        using (MessageScope.BeginConversation("conversation-from-request"))
        {
            _currentInConversation = MessageScope.Current;
        }
    }

    public void WhenAConversationIsBegunWithAnEmptyCorrelationId()
    {
        _beginAction = () => MessageScope.BeginConversation(" ").Dispose();
    }

    public void ThenTheInnerMessageShouldBeCurrentWhileItsHandlerRuns()
    {
        _currentWhileInnerHandlerRuns.ShouldBe("inner");
    }

    public void ThenTheOuterMessageShouldBeCurrentAgainAfterwards()
    {
        _currentAfterInnerHandler.ShouldBe("outer");
    }

    public void ThenNoScopeShouldBeCurrentOnceBothHandlersFinish()
    {
        _currentAfterOuterHandler.ShouldBeNull();
    }

    public void ThenTheScopeShouldHaveTheCorrelationIdButNoMessageId()
    {
        _currentInConversation.ShouldNotBeNull();

        _currentInConversation!.CorrelationId.ShouldBe("conversation-from-request");
        _currentInConversation.MessageId.ShouldBeNull();
    }

    public void ThenBeginningShouldFailBecauseTheCorrelationIdIsEmpty()
    {
        _beginAction.ShouldNotBeNull();

        _beginAction!.ShouldThrow<ArgumentException>().Message.ShouldStartWith("A correlation id can't be empty.");
    }
}
