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

internal class SagaContext<TState, TMessage> : ISagaContext<TState, TMessage>, ISagaDeadlineWriter
    where TState : class
{
    private readonly IMessageContext<TMessage> _context;
    private readonly IRoute66Router _router;
    private readonly string _inputReceipt;
    private readonly SagaHistory _history;
    private readonly Func<Type, SagaMessageMapping?> _resolve;
    private readonly bool _supportsMaintenance;
    private bool _closed;

    public SagaContext(IMessageContext<TMessage> context, IRoute66Router router, string sagaKey, TState state, bool isNew,
        string inputReceipt, SagaHistory history, Func<Type, SagaMessageMapping?> resolve, bool supportsMaintenance)
    {
        _context = context;
        _router = router;
        _inputReceipt = inputReceipt;
        _history = history;
        _resolve = resolve;
        _supportsMaintenance = supportsMaintenance;
        SagaKey = sagaKey;
        State = state;
        IsNew = isNew;
    }

    public TMessage Message => _context.Message;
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

    internal void Close() => _closed = true;

    void ISagaDeadlineWriter.SetDeadline<T>(string name, DateTimeOffset dueAt, T message)
    {
        EnsureDeadlineWriter();
        var mapping = _resolve(typeof(T));
        if (message is null || mapping?.Role != SagaLifecycleRole.Continue || mapping.KeyOf(message) != SagaKey)
        {
            throw new InvalidOperationException("A deadline must target a registered continuation on the same saga key.");
        }
        var snapshot = JsonSerializer.SerializeToElement(message);
        if (snapshot.Deserialize<T>() is not { } replay || mapping.KeyOf(replay) != SagaKey)
        {
            throw new InvalidOperationException("The stored deadline cannot recover the same saga key.");
        }
        var deadlines = _history.Deadlines ??= new();
        deadlines.RemoveAll(existing => existing.Name == name);
        deadlines.Add(new SagaDeadline
        {
            Name = name,
            InstanceId = _history.InstanceId,
            Generation = Guid.NewGuid().ToString("N"),
            DueAt = dueAt.ToUniversalTime(),
            MessageId = Guid.NewGuid().ToString("N"),
            CorrelationId = CorrelationId,
            CausationId = MessageId,
            Contract = UnsentMessages.StoredName(typeof(T)),
            Message = snapshot
        });
    }

    bool ISagaDeadlineWriter.CancelDeadline(string name)
    {
        EnsureDeadlineWriter();
        return _history.Deadlines?.RemoveAll(existing => existing.Name == name) > 0;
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
        SetOutcome(SagaOutcome.Finished);
    }

    public void Cancel()
    {
        SetOutcome(SagaOutcome.Cancelled);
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
        cancellationToken.ThrowIfCancellationRequested();
        if (!UnsentMessages.RoutesFor(_router).CommandTypes.Contains(typeof(TCommand)))
        {
            throw new InvalidOperationException($"No route found for command type {typeof(TCommand).FullName}");
        }

        HeldMessages.Add(UnsentMessages.Command(message, NextMessage(), _inputReceipt));
        return Task.CompletedTask;
    }

    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!UnsentMessages.RoutesFor(_router).EventTypes.Contains(typeof(TEvent)))
        {
            throw new InvalidOperationException($"No route found for event type {typeof(TEvent).FullName}");
        }

        HeldMessages.Add(UnsentMessages.Event(message, NextMessage(), _inputReceipt));
        return Task.CompletedTask;
    }

    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        return _context.ScheduleSendAsync(message, deliverAt, cancellationToken);
    }

    public Task<ScheduledMessage> ScheduleSendAsync<TCommand>(TCommand message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        return _context.ScheduleSendAsync(message, delay, cancellationToken);
    }

    public Task<bool> CancelScheduledSendAsync<TCommand>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TCommand : ICommand
    {
        return _context.CancelScheduledSendAsync<TCommand>(scheduledMessageId, cancellationToken);
    }

    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, DateTimeOffset deliverAt, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        return _context.SchedulePublishAsync(message, deliverAt, cancellationToken);
    }

    public Task<ScheduledMessage> SchedulePublishAsync<TEvent>(TEvent message, TimeSpan delay, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        return _context.SchedulePublishAsync(message, delay, cancellationToken);
    }

    public Task<bool> CancelScheduledPublishAsync<TEvent>(string scheduledMessageId, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        return _context.CancelScheduledPublishAsync<TEvent>(scheduledMessageId, cancellationToken);
    }

    public Task<TResult> QueryAsync<TQuery, TResult>(TQuery message, CancellationToken cancellationToken = default)
        where TQuery : IQuery<TResult>
    {
        return _context.QueryAsync<TQuery, TResult>(message, cancellationToken);
    }

    private MessageMetadata NextMessage()
    {
        return new MessageMetadata(Guid.NewGuid().ToString(), _context.CorrelationId, _context.MessageId);
    }
}
