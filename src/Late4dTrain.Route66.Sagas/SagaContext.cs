using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Sagas;

internal class SagaContext<TState, TMessage> : ISagaContext<TState, TMessage>
    where TState : class
{
    private readonly IMessageContext<TMessage> _context;

    public SagaContext(IMessageContext<TMessage> context, string sagaKey, TState state, bool isNew)
    {
        _context = context;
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
        HeldMessages.Add(UnsentMessages.Command(message, NextMessage()));
        return Task.CompletedTask;
    }

    public Task PublishAsync<TEvent>(TEvent message, CancellationToken cancellationToken = default) where TEvent : IEvent
    {
        HeldMessages.Add(UnsentMessages.Event(message, NextMessage()));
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
