using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Abstractions.Transport;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Routing;

/// <summary>Outgoing contract types available to durable dispatchers for safe replay.</summary>
public interface IOutgoingRouteCatalog
{
    IEnumerable<Type> CommandTypes { get; }
    IEnumerable<Type> EventTypes { get; }
}

public partial class Route66Router : IRoute66Router, IOutgoingRouteCatalog
{
    private readonly IReadOnlyDictionary<Type, ICommandTransport> _commandRoutes;
    private readonly IReadOnlyDictionary<Type, IEventTransport> _eventRoutes;
    private readonly IReadOnlyDictionary<Type, IQueryTransport> _queryRoutes;
    private readonly TimeProvider _timeProvider;

    public Route66Router(
        IReadOnlyDictionary<Type, ICommandTransport> commandRoutes,
        IReadOnlyDictionary<Type, IEventTransport> eventRoutes,
        IReadOnlyDictionary<Type, IQueryTransport> queryRoutes,
        TimeProvider? timeProvider = null)
    {
        _commandRoutes = commandRoutes;
        _eventRoutes = eventRoutes;
        _queryRoutes = queryRoutes;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public IEnumerable<Type> CommandTypes => _commandRoutes.Keys;
    public IEnumerable<Type> EventTypes => _eventRoutes.Keys;

    public async Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        var transport = GetCommandTransport<TCommand>();
        if (OutgoingCaptureScope.For(this) is { } batch)
        {
            batch.Send(message, cancellationToken);
            return;
        }

        await transport.SendAsync(message, cancellationToken);
    }

    public async Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        return await GetCommandTransport<TCommand>().ScheduleSendAsync(message, deliverAt, cancellationToken);
    }

    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        return ScheduleSendAsync(message, DeliveryTimeAfter(delay), cancellationToken);
    }

    public async Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        if (scheduledMessageId is null)
        {
            throw new ArgumentNullException(nameof(scheduledMessageId));
        }

        return await GetCommandTransport<TCommand>().CancelScheduledSendAsync<TCommand>(scheduledMessageId, cancellationToken);
    }

    public async Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        var transport = GetEventTransport<TEvent>();
        if (OutgoingCaptureScope.For(this) is { } batch)
        {
            batch.Publish(message, cancellationToken);
            return;
        }

        await transport.PublishAsync(message, cancellationToken);
    }

    public async Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        return await GetEventTransport<TEvent>().SchedulePublishAsync(message, deliverAt, cancellationToken);
    }

    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        return SchedulePublishAsync(message, DeliveryTimeAfter(delay), cancellationToken);
    }

    public async Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        if (scheduledMessageId is null)
        {
            throw new ArgumentNullException(nameof(scheduledMessageId));
        }

        return await GetEventTransport<TEvent>().CancelScheduledPublishAsync<TEvent>(scheduledMessageId, cancellationToken);
    }

    public async Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        var queryType = typeof(TQuery);
        if (_queryRoutes.TryGetValue(queryType, out var transport))
        {
            return await transport.QueryAsync<TQuery, TResult>(message, cancellationToken);
        }

        throw new InvalidOperationException($"No route found for query type {queryType.FullName}");
    }

    private ICommandTransport GetCommandTransport<TCommand>()
    {
        var commandType = typeof(TCommand);
        if (_commandRoutes.TryGetValue(commandType, out var transport))
        {
            return transport;
        }

        throw new InvalidOperationException($"No route found for command type {commandType.FullName}");
    }

    private IEventTransport GetEventTransport<TEvent>()
    {
        var eventType = typeof(TEvent);
        if (_eventRoutes.TryGetValue(eventType, out var transport))
        {
            return transport;
        }

        throw new InvalidOperationException($"No route found for event type {eventType.FullName}");
    }

    private DateTimeOffset DeliveryTimeAfter(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(delay), delay, "A delay can't be negative.");
        }

        return _timeProvider.GetUtcNow() + delay;
    }
}
