namespace Late4dTrain.Route66.Messaging;

// The conversation the running code belongs to, and the message it is handling, if any. Transports set it around a
// handler, so everything sent while the handler runs continues the conversation, through any router, however deep in
// the call stack. It flows with async calls, but not into work queued elsewhere, such as a background service; there,
// send through the handler's context, which restores it. BeginConversation starts one at an entry point.
public class MessageScope
{
    private static readonly AsyncLocal<MessageScope?> CurrentScope = new();

    private MessageScope(string correlationId, string? messageId)
    {
        CorrelationId = correlationId;
        MessageId = messageId;
    }

    // Null outside any handler or conversation.
    public static MessageScope? Current => CurrentScope.Value;

    public string CorrelationId { get; }

    // The message being handled, or null in a conversation begun outside a handler.
    public string? MessageId { get; }

    // For an entry point, e.g. an HTTP request carrying a correlation id: messages sent inside the scope join that
    // conversation instead of starting their own.
    public static IDisposable BeginConversation(string correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
        {
            throw new ArgumentException("A correlation id can't be empty.", nameof(correlationId));
        }

        return Begin(new MessageScope(correlationId, null));
    }

    // For transports, around a message's handlers.
    public static IDisposable BeginHandling(MessageMetadata message)
    {
        return Begin(new MessageScope(message.CorrelationId, message.MessageId));
    }

    // Disposing the result restores the scope that was current before.
    private static IDisposable Begin(MessageScope scope)
    {
        var restore = new Restore(CurrentScope.Value);
        CurrentScope.Value = scope;

        return restore;
    }

    private sealed class Restore : IDisposable
    {
        private readonly MessageScope? _previous;

        public Restore(MessageScope? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            CurrentScope.Value = _previous;
        }
    }
}
