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
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Sagas;

// Runs one saga step:
// 1. find the saga by the message's key, and first send anything an earlier step left unsent;
// 2. skip a message the saga already handled: a broker can deliver one again, and a resent message keeps its ID;
// 3. start the saga or load its state, run the step, and apply its lifecycle outcome;
// 4. save the state, the messages the step sent, and the message's ID, in one write (a transactional outbox);
// 5. send those messages, then clear them.
// If another message for the same saga saved first, the step runs again on the newer state. Once step 4 has succeeded the
// step is done: a failure in step 5 is logged, and the messages go out with the saga's next step or the resender.
internal static class SagaRunner
{
    // Saga steps log under Route66's category, not the saga's own, so one filter covers everything Route66 logs. Each
    // entry names the saga.
    public const string LoggerCategory = "Late4dTrain.Route66.Sagas.SagaRunner";

    private const int MaxAttempts = 5;

    public static async Task RunAsync<TSaga, TState, TMessage>(
        TSaga saga,
        SagaDefinition<TSaga, TState> definition,
        ISagaStateStore store,
        IRoute66Router router,
        SagaSettings settings,
        ILogger logger,
        SagaMetrics metrics,
        IMessageContext<TMessage> context,
        CancellationToken cancellationToken)
        where TSaga : class
        where TState : class, new()
        where TMessage : IMessage
    {
        var mapping = definition.MappingFor(typeof(TMessage));
        var sagaKey = mapping.KeyOf(context.Message!);
        var step = (ISagaHandler<TState, TMessage>)saga;
        var handledKey = context is MessageContext<TMessage> delivery ? delivery.HandledKey : context.MessageId;

        for (var attempt = 1; ; attempt++)
        {
            var stored = await store.FindAsync(definition.Name, sagaKey, cancellationToken);
            // Direct handlers can call back into this saga while its outbox is being sent. The outer sender
            // still owns that batch. Save the nested step's messages behind it instead of sending it again.
            if (stored?.UnsentMessages is not null && !OutboxDelivery.TryJoin(store, definition.Name, sagaKey))
            {
                // An earlier step's messages go out before this step runs, so the saga's messages keep their order.
                await UnsentMessages.SendAndClearAsync(store, router, definition.Name, sagaKey, stored, cancellationToken);
                continue;
            }

            var handledMessageIds = stored?.HandledMessageIds is null
                ? new List<string>()
                : JsonSerializer.Deserialize<List<string>>(stored.HandledMessageIds) ?? new List<string>();
            if (handledMessageIds.Contains(handledKey))
            {
                SagaLog.MessageAlreadyHandled(logger, typeof(TMessage).FullName, context.MessageId, definition.Name, sagaKey);
                metrics.Skipped(definition.Name, SagaMetrics.AlreadyHandled);
                return;
            }

            // A terminal saga can still have a record while its last messages are being delivered.
            var isNew = stored?.State is null;
            if (isNew && mapping.Role != SagaLifecycleRole.Start)
            {
                SagaLog.NoSagaRunning(logger, typeof(TMessage).FullName, context.MessageId, definition.Name, sagaKey);
                metrics.Skipped(definition.Name, SagaMetrics.NotRunning);
                return;
            }

            var state = stored?.State is null ? new TState() : JsonSerializer.Deserialize<TState>(stored.State) ?? new TState();
            var sagaContext = new SagaContext<TState, TMessage>(context, sagaKey, state, isNew);
            await step.HandleAsync(sagaContext, cancellationToken);
            sagaContext.ApplyLifecycleRole(mapping.Role);

            var record = new SagaRecord(
                sagaContext.IsFinished || sagaContext.IsCancelled ? null : JsonSerializer.Serialize(sagaContext.State),
                UnsentMessages.Append(stored?.UnsentMessages, sagaContext.HeldMessages),
                JsonSerializer.Serialize(Remember(handledMessageIds, handledKey, settings.HandledMessageIdsToKeep)));
            string? savedVersion;
            try
            {
                savedVersion = await SaveAsync(store, definition.Name, sagaKey, stored, record, cancellationToken);
            }
            catch (SagaConflictException) when (attempt < MaxAttempts)
            {
                SagaLog.SagaChangedMeanwhile(logger, definition.Name, sagaKey, context.MessageId, attempt + 1);
                metrics.Conflict(definition.Name);
                continue;
            }

            if (isNew)
            {
                SagaLog.SagaStarted(logger, definition.Name, sagaKey, typeof(TMessage).FullName, context.MessageId);
            }

            if (sagaContext.IsFinished)
            {
                SagaLog.SagaFinished(logger, definition.Name, sagaKey, typeof(TMessage).FullName, context.MessageId);
            }
            else if (sagaContext.IsCancelled)
            {
                SagaLog.SagaCancelled(logger, definition.Name, sagaKey, typeof(TMessage).FullName, context.MessageId);
            }

            if (stored?.UnsentMessages is null && savedVersion is not null && record.UnsentMessages is not null)
            {
                try
                {
                    var saved = new StoredSagaState(record.State, record.UnsentMessages, record.HandledMessageIds, savedVersion);
                    await UnsentMessages.SendAndClearAsync(store, router, definition.Name, sagaKey, saved, cancellationToken);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    SagaLog.StepMessagesNotSent(logger, exception, definition.Name, sagaKey, context.MessageId);
                }
            }

            return;
        }
    }

    // The most recent IDs, newest last.
    private static IEnumerable<string> Remember(List<string> handledMessageIds, string messageId, int keep)
    {
        handledMessageIds.Add(messageId);

        return handledMessageIds.Skip(Math.Max(0, handledMessageIds.Count - keep));
    }

    // Returns the saga's new version, or null when a terminal saga has nothing left to send.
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
