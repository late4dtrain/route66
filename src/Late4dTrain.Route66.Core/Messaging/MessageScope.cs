using Late4dTrain.Route66.Recoverability;

namespace Late4dTrain.Route66.Messaging;

// The conversation the running code belongs to, and the message it is handling, if any. Transports set it around a
// handler, so everything sent while the handler runs continues the conversation, through any router, however deep in
// the call stack. It flows with async calls, but not into work queued elsewhere, such as a background service; there,
// send through the handler's context, which restores it. BeginConversation starts one at an entry point.
public class MessageScope
{
    private static readonly AsyncLocal<MessageScope?> CurrentScope = new();

    private MessageScope(string correlationId, string? messageId, MessageMetadata? sendingAs = null)
    {
        CorrelationId = correlationId;
        MessageId = messageId;
        SendingAs = sendingAs;
    }

    // Null outside any handler or conversation.
    public static MessageScope? Current => CurrentScope.Value;

    // A decorator can replace the public context, which does not expose the
    // producer's source or the retry state of this particular dispatch.
    internal (MessageMetadata Metadata, HandlerAttempts? Attempts)? Delivery { get; private set; }

    public string CorrelationId { get; }

    // The message being handled, or null in a conversation begun outside a handler.
    public string? MessageId { get; }

    // Set by BeginSendingAs: the identity the next message sent takes.
    public MessageMetadata? SendingAs { get; }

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

    internal static IDisposable BeginHandlerAttempt(MessageMetadata message, HandlerAttempts? attempts)
    {
        return Begin(new MessageScope(message.CorrelationId, message.MessageId) { Delivery = (message, attempts) });
    }

    // A message sent inside the scope goes out as message: with its id, correlation id and causation id, rather than new
    // ones. For sending a stored message again under the identity it was given when it was stored, so that a receiver
    // can recognise the repeat. Send one message per scope.
    public static IDisposable BeginSendingAs(MessageMetadata message)
    {
        return Begin(new MessageScope(message.CorrelationId, CurrentScope.Value?.MessageId, message));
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
