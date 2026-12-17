using Late4dTrain.Route66.Execution;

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
        var parent = Current;
        _attempt = parent?._attempt;
        // Starting another conversation does not turn a callback or a restored send into a root publication.
        RestrictsBatching = messageId is not null || sendingAs is not null || parent?.RestrictsBatching == true;
    }

    // Null outside any handler or conversation.
    public static MessageScope? Current => CurrentScope.Value is { _attributesOnly: false } scope ? scope : null;

    // Event attributes alone do not start a conversation. Each independent root send
    // must still use its own message ID as the correlation ID.
    private bool _attributesOnly;
    internal static EventMetadata? PendingEvent => CurrentScope.Value?.OutgoingEvent;

    // A decorator can replace the public context, which does not expose the
    // producer's source or the retry state of this particular dispatch.
    private MessageScope? _attempt;
    private volatile DeliveryInfo? _delivery;
    internal DeliveryInfo? Delivery => _attempt?._delivery;
    internal bool RestrictsBatching { get; }

    public string CorrelationId { get; }

    // The message being handled, or null in a conversation begun outside a handler.
    public string? MessageId { get; }

    // Set by BeginSendingAs: the identity the next message sent takes.
    public MessageMetadata? SendingAs { get; }
    private EventMetadata? OutgoingEvent { get; set; }
    internal IReadOnlyDictionary<string, string>? Propagated { get; private set; }

    /// <summary>Supply event attributes without replacing a restored identity or starting a conversation.</summary>
    public static IDisposable BeginEvent(EventMetadata metadata)
    {
        if (metadata is null) throw new ArgumentNullException(nameof(metadata));
        var parent = Current;
        var restored = parent?.SendingAs;
        var sendingAs = restored is null ? null : MessageMetadata.FromSnapshot(restored.MessageId,
            restored.CorrelationId, restored.CausationId, metadata.Overlay(restored.Event));
        var scope = new MessageScope(parent?.CorrelationId ?? string.Empty, parent?.MessageId, sendingAs)
        {
            _attributesOnly = parent is null,
            OutgoingEvent = metadata,
            Propagated = parent?.Propagated
        };
        return Begin(scope);
    }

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
        return Begin(new MessageScope(message.CorrelationId, message.MessageId)
        {
            OutgoingEvent = PendingEvent,
            Propagated = message.Propagated
        });
    }

    internal static IDisposable BeginHandlerAttempt(DeliveryInfo delivery)
    {
        var scope = new MessageScope(delivery.Metadata.CorrelationId, delivery.Metadata.MessageId)
        {
            _delivery = delivery,
            Propagated = delivery.Metadata.Propagated
        };
        scope._attempt = scope;
        return Begin(scope);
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
        var restore = new Restore(scope, CurrentScope.Value);
        CurrentScope.Value = scope;

        return restore;
    }

    private sealed class Restore : IDisposable
    {
        private readonly MessageScope? _previous;

        private readonly MessageScope _scope;

        public Restore(MessageScope scope, MessageScope? previous)
        {
            _scope = scope;
            _previous = previous;
        }

        public void Dispose()
        {
            _scope._delivery = null;
            CurrentScope.Value = _previous;
        }
    }
}
