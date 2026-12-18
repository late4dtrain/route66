using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Sagas;

internal class SagaContext<TState, TMessage> : ISagaContext<TState, TMessage>, ISagaDeadlineWriter, IMessageMetadataContext
    where TState : class
{
    private readonly IMessageContext<TMessage> _context;
    private readonly IRoute66Router _router;
    private readonly string _inputReceipt;
    private readonly SagaContracts _contracts;
    private readonly SagaHistory _history;
    private readonly IReadOnlyDictionary<Type, SagaMessageMapping> _mappings;
    private readonly bool _supportsMaintenance;
    private readonly object _gate = new();
    private volatile bool _closed;

    public SagaContext(IMessageContext<TMessage> context, IRoute66Router router, string sagaKey, TState state, bool isNew,
        MessageMetadata metadata, SagaContracts contracts, SagaHistory history,
        IReadOnlyDictionary<Type, SagaMessageMapping> mappings, bool supportsMaintenance)
    {
        _context = context;
        _router = router;
        Metadata = metadata;
        _inputReceipt = metadata.Identity.StorageKey;
        _contracts = contracts;
        _history = history;
        _mappings = mappings;
        _supportsMaintenance = supportsMaintenance;
        SagaKey = sagaKey;
        State = state;
        IsNew = isNew;
    }

    public TMessage Message => _context.Message;
    public MessageMetadata Metadata { get; }
    public string MessageId => _context.MessageId;
    public string CorrelationId => _context.CorrelationId;
    public string? CausationId => _context.CausationId;
    public string SagaKey { get; }
    public TState State { get; }
    public bool IsNew { get; }
    private SagaOutcome _outcome;

    public bool IsFinished => _outcome == SagaOutcome.Finished;
    public bool IsCancelled => _outcome == SagaOutcome.Cancelled;
    internal bool IsTerminal => IsFinished || IsCancelled;

    // Stored with the saga's state, then sent; see ISagaContext.
    public List<UnsentMessage> HeldMessages { get; } = new();

    // Never hold the gate during user code or serialization. A capture racing the
    // return of the callback either joins this step's snapshot or fails visibly.
    internal void Close()
    {
        lock (_gate) _closed = true;
    }

    private void EnsureOpen()
    {
        if (_closed) throw new InvalidOperationException("The saga step has closed. Await all work inside the handler.");
    }

    private Task Capture(UnsentMessage message)
    {
        lock (_gate)
        {
            EnsureOpen();
            HeldMessages.Add(message);
        }
        return Task.CompletedTask;
    }

    void ISagaDeadlineWriter.SetDeadline<T>(string name, DateTimeOffset dueAt, T message)
    {
        EnsureDeadlineWriter();
        if (message is null || !_mappings.TryGetValue(typeof(T), out var mapping) ||
            mapping.Role != SagaLifecycleRole.Continue || mapping.KeyOf(message) != SagaKey)
        {
            throw new InvalidOperationException("A deadline must target a registered continuation on the same saga key.");
        }
        var snapshot = JsonSerializer.SerializeToElement(message);
        if (snapshot.Deserialize<T>() is not { } replay || mapping.KeyOf(replay) != SagaKey)
        {
            throw new InvalidOperationException("The stored deadline cannot recover the same saga key.");
        }
        var kind = SagaContracts.Kind(typeof(T));
        var contract = _contracts.CurrentName(typeof(T), _mappings
            .Where(pair => pair.Value.Role == SagaLifecycleRole.Continue && SagaContracts.Kind(pair.Key) == kind)
            .Select(pair => pair.Key));
        if (!MessageMetadata.IsValidIdentifier(contract))
            throw new InvalidOperationException("The deadline contract cannot be stored.");
        var metadata = NextMessage();
        var deadline = new SagaDeadline
        {
            Version = 1,
            Kind = kind,
            Event = metadata.Event,
            Name = name,
            InstanceId = _history.InstanceId,
            Generation = Guid.NewGuid().ToString("N"),
            DueAt = dueAt.ToUniversalTime(),
            MessageId = metadata.MessageId,
            CorrelationId = metadata.CorrelationId,
            CausationId = metadata.CausationId!,
            Contract = contract,
            Message = snapshot
        };
        lock (_gate)
        {
            EnsureOpen();
            var deadlines = _history.Deadlines ??= new();
            deadlines.RemoveAll(existing => existing.Name == name);
            deadlines.Add(deadline);
        }
    }

    bool ISagaDeadlineWriter.CancelDeadline(string name)
    {
        lock (_gate)
        {
            EnsureDeadlineWriter();
            return _history.Deadlines?.RemoveAll(existing => existing.Name == name) > 0;
        }
    }

    private void EnsureDeadlineWriter()
    {
        if (_closed || !_supportsMaintenance)
        {
            throw new InvalidOperationException("Deadline changes require an active saga step and an ISagaMaintenanceQuery store.");
        }
    }

    public void Finish()
    {
        lock (_gate)
        {
            EnsureOpen();
            SetOutcome(SagaOutcome.Finished);
        }
    }

    public void Cancel()
    {
        lock (_gate)
        {
            EnsureOpen();
            SetOutcome(SagaOutcome.Cancelled);
        }
    }

    public void ApplyLifecycleRole(SagaLifecycleRole role)
    {
        var requiredOutcome = role switch
        {
            SagaLifecycleRole.End => SagaOutcome.Finished,
            SagaLifecycleRole.Cancel => SagaOutcome.Cancelled,
            _ => SagaOutcome.None
        };

        if (requiredOutcome != SagaOutcome.None)
        {
            SetOutcome(requiredOutcome);
        }
    }

    private void SetOutcome(SagaOutcome outcome)
    {
        if (_outcome != SagaOutcome.None && _outcome != outcome)
        {
            throw new InvalidOperationException("A saga step can't finish and cancel in the same invocation.");
        }

        _outcome = outcome;
    }

    // Held until the state is saved; see ISagaContext. Each gets its identity now, as if sent from this step's handler.
    public Task SendAsync<TCommand>(TCommand message, CancellationToken cancellationToken = default) where TCommand : ICommand
    {
        EnsureOpen();
        cancellationToken.ThrowIfCancellationRequested();
        var routes = UnsentMessages.RoutesFor(_router).CommandTypes;
        if (!routes.Contains(typeof(TCommand)))
        {
            throw new InvalidOperationException($"No route found for command type {typeof(TCommand).FullName}");
        }

        return Capture(UnsentMessages.Command(message, NextMessage(), _inputReceipt, _contracts.CurrentName(typeof(TCommand), routes)));
    }

    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        EnsureOpen();
        cancellationToken.ThrowIfCancellationRequested();
        var routes = UnsentMessages.RoutesFor(_router).EventTypes;
        if (!routes.Contains(typeof(TEvent)))
        {
            throw new InvalidOperationException($"No route found for event type {typeof(TEvent).FullName}");
        }

        return Capture(UnsentMessages.Event(message, NextMessage(), _inputReceipt, _contracts.CurrentName(typeof(TEvent), routes)));
    }

    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        EnsureOpen();
        return _context.ScheduleSendAsync(message, deliverAt, cancellationToken);
    }

    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        EnsureOpen();
        return _context.ScheduleSendAsync(message, delay, cancellationToken);
    }

    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        EnsureOpen();
        return _context.CancelScheduledSendAsync<TCommand>(scheduledMessageId, cancellationToken);
    }

    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        EnsureOpen();
        return _context.SchedulePublishAsync(message, deliverAt, cancellationToken);
    }

    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        EnsureOpen();
        return _context.SchedulePublishAsync(message, delay, cancellationToken);
    }

    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        EnsureOpen();
        return _context.CancelScheduledPublishAsync<TEvent>(scheduledMessageId, cancellationToken);
    }

    public Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        EnsureOpen();
        return _context.QueryAsync<TQuery, TResult>(message, cancellationToken);
    }

    private MessageMetadata NextMessage()
    {
        using var scope = MessageScope.BeginHandling(Metadata);
        var child = MessageMetadata.ForNewMessage();
        var correlation = _context.CorrelationId;
        var cause = _context.MessageId;
        MessageMetadata.ValidateIdentity(cause, correlation, _context.CausationId);
        return MessageMetadata.FromSnapshot(child.MessageId, correlation, cause, child.Event);
    }
}
