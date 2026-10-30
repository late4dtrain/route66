using FluentAssertions;
using Late4dTrain.Route66.Messaging;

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
        _currentWhileInnerHandlerRuns.Should().Be("inner");
    }

    public void ThenTheOuterMessageShouldBeCurrentAgainAfterwards()
    {
        _currentAfterInnerHandler.Should().Be("outer");
    }

    public void ThenNoScopeShouldBeCurrentOnceBothHandlersFinish()
    {
        _currentAfterOuterHandler.Should().BeNull();
    }

    public void ThenTheScopeShouldHaveTheCorrelationIdButNoMessageId()
    {
        _currentInConversation.Should().NotBeNull();

        _currentInConversation!.CorrelationId.Should().Be("conversation-from-request");
        _currentInConversation.MessageId.Should().BeNull();
    }

    public void ThenBeginningShouldFailBecauseTheCorrelationIdIsEmpty()
    {
        _beginAction.Should().NotBeNull();

        _beginAction!.Should().Throw<ArgumentException>().WithMessage("A correlation id can't be empty.*");
    }
}
