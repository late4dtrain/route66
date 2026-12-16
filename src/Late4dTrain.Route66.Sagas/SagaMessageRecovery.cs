using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Sagas;

// A committed ordinary receipt can also cover the decorator around a saga.
// Only retry messages already authorized and saved by this delivery. In
// particular, never start a new saga behind a decorator after a terminal delete.
internal sealed class SagaMessageRecovery<TSaga, TState, TMessage, TAdapter> : ISagaMessageRecovery<TMessage>
    where TSaga : class
    where TState : class, new()
    where TMessage : IMessage
{
    private readonly SagaDefinition<TSaga, TState> _definition;
    private readonly ISagaStateStore _store;
    private readonly IRoute66Router _router;
    private readonly SagaSettings _settings;

    public SagaMessageRecovery(SagaDefinition<TSaga, TState> definition, ISagaStateStore store,
        IRoute66Router router, SagaSettings settings)
    {
        _definition = definition;
        _store = store;
        _router = router;
        _settings = settings;
    }

    public Type AdapterType => typeof(TAdapter);

    public async Task RetryPendingAsync(MessageContext<TMessage> context, CancellationToken token)
    {
        var name = _definition.Name;
        var key = _definition.MappingFor(typeof(TMessage)).KeyOf(context.Message!);
        var stored = await _store.FindAsync(name, key, token);
        if (stored?.UnsentMessages is null)
        {
            return;
        }

        var history = SagaHistory.Read(stored);
        if (!history.BelongsTo(_settings.Source) || !history.MessageIds.Contains(context.HandledKey)
            || OutboxDelivery.TryJoin(_store, name, key))
        {
            return;
        }

        using var independent = OutboxScope.Enter(null);
        var pending = history.ForDelivery(stored, _settings.Source);
        await UnsentMessages.SendAndClearAsync(_store, _router, name, key, pending, token);
    }
}
