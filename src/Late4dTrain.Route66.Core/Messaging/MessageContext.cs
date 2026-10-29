namespace Late4dTrain.Route66.Messaging;

// The message whose handler is running. Messages sent while it runs record its id as their causation id.
public class MessageContext
{
    private static readonly AsyncLocal<MessageContext?> CurrentContext = new();

    private MessageContext(string messageId)
    {
        MessageId = messageId;
    }

    // Null outside a handler.
    public static MessageContext? Current => CurrentContext.Value;

    public string MessageId { get; }

    // Transports call this around a handler. Disposing the result restores the context that was current before.
    public static IDisposable Begin(string messageId)
    {
        var scope = new Scope(CurrentContext.Value);
        CurrentContext.Value = new MessageContext(messageId);

        return scope;
    }

    private sealed class Scope : IDisposable
    {
        private readonly MessageContext? _previous;

        public Scope(MessageContext? previous)
        {
            _previous = previous;
        }

        public void Dispose()
        {
            CurrentContext.Value = _previous;
        }
    }
}
