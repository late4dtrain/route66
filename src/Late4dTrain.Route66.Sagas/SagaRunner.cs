using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Sagas;

// Runs one saga step:
// 1. find the saga by the message's key, and first send anything an earlier step left unsent;
// 2. start the saga or load its state, and run the step;
// 3. save the state together with the messages the step sent, in one write (a transactional outbox);
// 4. send those messages, then clear them.
// If another message for the same saga saved first, the step runs again on the newer state. Once step 3 has succeeded the
// step is done: a failure in step 4 is logged, and the messages go out with the saga's next step or the resender.
internal static class SagaRunner
{
    private const int MaxAttempts = 5;

    public static async Task RunAsync<TSaga, TState, TMessage>(
        TSaga saga,
        SagaDefinition<TSaga, TState> definition,
        ISagaStateStore store,
        IRouter router,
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
            if (stored?.UnsentMessages is not null)
            {
                // An earlier step's messages go out before this step runs, so the saga's messages keep their order.
                await UnsentMessages.SendAndClearAsync(store, router, definition.Name, sagaKey, stored, cancellationToken);
                continue;
            }

            if (stored is null && !mapping.Starts)
            {
                logger.LogInformation(
                    "Ignoring {MessageType} {MessageId}: no {SagaName} saga with key {SagaKey} is running.",
                    typeof(TMessage).FullName, context.MessageId, definition.Name, sagaKey);
                return;
            }

            var state = stored?.State is null ? new TState() : JsonSerializer.Deserialize<TState>(stored.State) ?? new TState();
            var sagaContext = new SagaContext<TState, TMessage>(context, sagaKey, state, isNew: stored is null);
            await step.HandleAsync(sagaContext, cancellationToken);

            var record = new SagaRecord(
                sagaContext.IsFinished ? null : JsonSerializer.Serialize(sagaContext.State),
                UnsentMessages.Serialize(sagaContext.HeldMessages));
            string? savedVersion;
            try
            {
                savedVersion = await SaveAsync(store, definition.Name, sagaKey, stored, record, cancellationToken);
            }
            catch (SagaConflictException) when (attempt < MaxAttempts)
            {
                logger.LogDebug(
                    "The {SagaName} saga with key {SagaKey} changed while handling {MessageId}; handling it again (attempt {Attempt}).",
                    definition.Name, sagaKey, context.MessageId, attempt + 1);
                continue;
            }

            if (savedVersion is not null && record.UnsentMessages is not null)
            {
                try
                {
                    var saved = new StoredSagaState(record.State, record.UnsentMessages, savedVersion);
                    await UnsentMessages.SendAndClearAsync(store, router, definition.Name, sagaKey, saved, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(
                        exception,
                        "The {SagaName} saga with key {SagaKey} saved its step for {MessageId}, but sending its messages failed; they are stored with the saga and will be sent again.",
                        definition.Name, sagaKey, context.MessageId);
                }
            }

            return;
        }
    }

    // Returns the saga's new version, or null when nothing is left to store: a finished saga with nothing to send.
    private static async Task<string?> SaveAsync(
        ISagaStateStore store,
        string sagaName,
        string sagaKey,
        StoredSagaState? stored,
        SagaRecord record,
        CancellationToken cancellationToken)
    {
        if (record.State is null && record.UnsentMessages is null)
        {
            if (stored is not null)
            {
                await store.DeleteAsync(sagaName, sagaKey, stored.Version, cancellationToken);
            }

            return null;
        }

        return stored is null
            ? await store.InsertAsync(sagaName, sagaKey, record, cancellationToken)
            : await store.UpdateAsync(sagaName, sagaKey, record, stored.Version, cancellationToken);
    }
}
