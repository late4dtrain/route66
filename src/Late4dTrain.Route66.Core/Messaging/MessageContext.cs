using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Recoverability;

namespace Late4dTrain.Route66.Messaging;

// Transports create one per message they dispatch. Each send goes through the router, so it reaches whichever transport
// routes that message type, inside this message's scope, so it continues the conversation even where the scope didn't
// flow, such as work the handler handed to a background queue.
public class MessageContext<TMessage> : IMessageContext<TMessage>
{
    private readonly MessageMetadata _metadata;
    private readonly IRoute66Router _router;

    public MessageContext(TMessage message, MessageMetadata metadata, IRoute66Router router)
    {
        Message = message;
        _metadata = metadata;
        _router = router;
    }

    public TMessage Message { get; }
    public string MessageId => _metadata.MessageId;
    public string CorrelationId => _metadata.CorrelationId;
    public string? CausationId => _metadata.CausationId;
    internal string HandledKey => _metadata.HandledKey;
    internal HandlerAttempts? Attempts { get; set; }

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
