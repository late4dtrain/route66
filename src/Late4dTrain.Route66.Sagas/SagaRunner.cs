using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Sagas;

// Runs one saga step: find the saga by the message's key, start it or load its state, run the step, save, and only then
// send what the step sent. If another message for the same saga saved first, the step runs again on the newer state.
internal static class SagaRunner
{
    private const int MaxAttempts = 5;

    public static async Task RunAsync<TSaga, TState, TMessage>(
        TSaga saga,
        SagaDefinition<TSaga, TState> definition,
        ISagaStateStore store,
        ILogger logger,
        IMessageContext<TMessage> context,
        CancellationToken cancellationToken)
        where TSaga : class
        where TState : class, new()
        where TMessage : IMessage
    {
        var mapping = definition.MappingFor(typeof(TMessage));
        var sagaKey = mapping.KeyOf(context.Message!);
        var step = (ISagaHandler<TState, TMessage>)saga;

        for (var attempt = 1; ; attempt++)
        {
            var stored = await store.FindAsync(definition.Name, sagaKey, cancellationToken);
            if (stored is null && !mapping.Starts)
            {
                logger.LogInformation(
                    "Ignoring {MessageType} {MessageId}: no {SagaName} saga with key {SagaKey} is running.",
                    typeof(TMessage).FullName, context.MessageId, definition.Name, sagaKey);
                return;
            }

            var state = stored is null ? new TState() : JsonSerializer.Deserialize<TState>(stored.State) ?? new TState();
            var sagaContext = new SagaContext<TState, TMessage>(context, sagaKey, state, isNew: stored is null);
            await step.HandleAsync(sagaContext, cancellationToken);

            try
            {
                await SaveAsync(store, definition.Name, sagaKey, stored, sagaContext, cancellationToken);
            }
            catch (SagaConflictException) when (attempt < MaxAttempts)
            {
                logger.LogDebug(
                    "The {SagaName} saga with key {SagaKey} changed while handling {MessageId}; handling it again (attempt {Attempt}).",
                    definition.Name, sagaKey, context.MessageId, attempt + 1);
                continue;
            }

            await sagaContext.SendHeldMessagesAsync();
            return;
        }
    }

    private static Task SaveAsync<TState, TMessage>(
        ISagaStateStore store,
        string sagaName,
        string sagaKey,
        StoredSagaState? stored,
        SagaContext<TState, TMessage> sagaContext,
        CancellationToken cancellationToken)
        where TState : class
    {
        if (sagaContext.IsFinished)
        {
            // A saga that starts and finishes in one step was never stored.
            return stored is null ? Task.CompletedTask : store.DeleteAsync(sagaName, sagaKey, stored.Version, cancellationToken);
        }

        var state = JsonSerializer.Serialize(sagaContext.State);

        return stored is null
            ? store.InsertAsync(sagaName, sagaKey, state, cancellationToken)
            : store.UpdateAsync(sagaName, sagaKey, state, stored.Version, cancellationToken);
    }
}
