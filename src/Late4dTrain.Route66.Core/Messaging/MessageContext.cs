using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;

namespace Late4dTrain.Route66.Messaging;

// A covariant IMessageContext<T> can reach a handler for a base contract.
internal interface IDeliveryContext
{
    MessageScope? Attempt { get; }
}

// Transports create one per message they dispatch. Each send goes through the router, so it reaches whichever transport
// routes that message type, inside this message's scope, so it continues the conversation even where the scope didn't
// flow, such as work the handler handed to a background queue.
public class MessageContext<TMessage> : IMessageContext<TMessage>, IDeliveryContext, IMessageMetadataContext
{
    private readonly MessageMetadata _metadata;
    private readonly IRoute66Router _router;
    private readonly MessageScope? _attempt;

    public MessageContext(TMessage message, MessageMetadata metadata, IRoute66Router router)
    {
        Message = message;
        _metadata = metadata;
        _router = router;

        // An awaited worker can receive this context without inheriting ExecutionContext.
        // Keep the scope so disposal still releases the delivery and its retry state.
        var scope = MessageScope.Current;
        if (ReferenceEquals(scope?.Delivery?.Metadata, metadata))
        {
            _attempt = scope;
        }
    }

    MessageScope? IDeliveryContext.Attempt => _attempt;
    public TMessage Message { get; }
    public string MessageId => _metadata.MessageId;
    public string CorrelationId => _metadata.CorrelationId;
    public string? CausationId => _metadata.CausationId;
    public MessageMetadata Metadata => _metadata;

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            await _router.SendAsync(message, cancellationToken);
        }
    }

    public async Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            return await _router.ScheduleSendAsync(message, deliverAt, cancellationToken);
        }
    }

    public async Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            return await _router.ScheduleSendAsync(message, delay, cancellationToken);
        }
    }

    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        return _router.CancelScheduledSendAsync<TCommand>(scheduledMessageId, cancellationToken);
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            await _router.PublishAsync(message, cancellationToken);
        }
    }

    public async Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            return await _router.SchedulePublishAsync(message, deliverAt, cancellationToken);
        }
    }

    public async Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            return await _router.SchedulePublishAsync(message, delay, cancellationToken);
        }
    }

    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        return _router.CancelScheduledPublishAsync<TEvent>(scheduledMessageId, cancellationToken);
    }

    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        using (MessageScope.BeginHandling(_metadata))
        {
            return await _router.QueryAsync<TQuery, TResult>(message, cancellationToken);
        }
    }
}
