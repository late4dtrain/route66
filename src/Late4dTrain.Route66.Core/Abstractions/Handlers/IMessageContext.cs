using Late4dTrain.Route66.Abstractions.Routers;

namespace Late4dTrain.Route66.Abstractions.Handlers;

// What a command or event handler receives: the message, where it sits in its conversation, and the router, so the
// handler can send, publish, query and schedule without injecting one. Messages sent through it continue the
// conversation: they keep its CorrelationId and name this message as their cause.
public interface IMessageContext : IRoute66Router
{
    string MessageId { get; }
    string CorrelationId { get; }

    // The id of the message whose handler sent this one, or null when it didn't come from a handler.
    string? CausationId { get; }
}

public interface IMessageContext<out TMessage> : IMessageContext
{
    TMessage Message { get; }
}
