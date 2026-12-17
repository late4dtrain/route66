using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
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

    // One entry per saga definition within a handler dispatch. A later subscriber can fail
    // after this step has finished and its terminal record has already been deleted.
    private sealed class StepAttempts
    {
        public string? InstanceId { get; set; }
        public bool Completed { get; set; }
    }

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
        // A decorator can hide the adapter's IIndependentHandler marker. Both pending
        // and newly saved sends must reach the router before the saga clears them.
        using var independent = OutgoingCaptureScope.Suppress();
        var delivery = context as MessageContext<TMessage>;
        var dispatch = DeliveryInfo.Current;
        if (dispatch?.Metadata.MessageId != context.MessageId)
        {
            dispatch = null;
        }

        var attempts = dispatch?.GetOrCreateState<StepAttempts>(definition) ?? new StepAttempts();
        if (attempts.Completed)
        {
            return;
        }

        var mapping = definition.MappingFor(typeof(TMessage));
        var sagaKey = mapping.KeyOf(context.Message!);
        var step = (ISagaHandler<TState, TMessage>)saga;
        var handledKey = dispatch?.Metadata.Identity.HandledKey ?? delivery?.Metadata.Identity.HandledKey ?? context.MessageId;

        for (var attempt = 1; ; attempt++)
        {
            var stored = await store.FindAsync(definition.Name, sagaKey, cancellationToken);
            var history = stored is null ? new SagaHistory() : SagaHistory.Read(stored);
            if (attempts.InstanceId is not null && attempts.InstanceId != history.InstanceId)
            {
                // A successful version check on a retry would otherwise apply the old step to a new run.
                SagaLog.SagaInstanceChanged(logger, definition.Name, sagaKey, context.MessageId);
                metrics.Skipped(definition.Name, SagaMetrics.InstanceChanged);
                attempts.Completed = true;
                return;
            }

            if (!history.BelongsTo(settings.Source))
            {
                throw new InvalidOperationException($"The {definition.Name} saga belongs to a different Route66 source.");
            }

            // A losing insert can join a concurrent start. Once we observe a live instance, even an
            // inline Direct handler called by the pending batch can replace it before we reload.
            if (stored?.State is not null)
            {
                attempts.InstanceId = history.InstanceId;
            }

            // A terminal record and its delivery history disappear once its last send succeeds.
            // Remember the result of this lookup before draining the outbox.
            var alreadyHandled = history.MessageIds.Contains(handledKey);

            // Direct handlers can call back into this saga while its outbox is being sent. The outer sender
            // still owns that batch. Save the nested step's messages behind it instead of sending it again.
            if (stored?.UnsentMessages is not null && !OutboxDelivery.TryJoin(store, definition.Name, sagaKey))
            {
                // An earlier step's messages go out before this step runs, so the saga's messages keep their order.
                var pending = history.ForDelivery(stored, settings.Source);
                await UnsentMessages.SendAndClearAsync(store, router, definition.Name, sagaKey, pending, cancellationToken);
                if (!alreadyHandled)
                {
                    continue;
                }
            }

            if (alreadyHandled)
            {
                SagaLog.MessageAlreadyHandled(logger, typeof(TMessage).FullName, context.MessageId, definition.Name, sagaKey);
                metrics.Skipped(definition.Name, SagaMetrics.AlreadyHandled);
                attempts.Completed = true;
                return;
            }

            // A terminal saga can still have a record while its last messages are being delivered.
            var isNew = stored?.State is null;
            if (isNew && mapping.Role != SagaLifecycleRole.Start)
            {
                SagaLog.NoSagaRunning(logger, typeof(TMessage).FullName, context.MessageId, definition.Name, sagaKey);
                metrics.Skipped(definition.Name, SagaMetrics.NotRunning);
                attempts.Completed = true;
                return;
            }

            if (isNew)
            {
                history.InstanceId = Guid.NewGuid().ToString("N");
            }

            var state = stored?.State is null ? new TState() : JsonSerializer.Deserialize<TState>(stored.State) ?? new TState();
            var sagaContext = new SagaContext<TState, TMessage>(context, sagaKey, state, isNew);
            cancellationToken.ThrowIfCancellationRequested();
            await step.HandleAsync(sagaContext, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            sagaContext.ApplyLifecycleRole(mapping.Role);

            if (sagaContext.HeldMessages.Count != 0 && dispatch is { } current)
            {
                var receipt = current.Metadata.Identity.StorageKey;
                foreach (var message in sagaContext.HeldMessages)
                {
                    message.InputReceipt = receipt;
                }
            }

            var record = new SagaRecord(
                sagaContext.IsTerminal ? null : JsonSerializer.Serialize(sagaContext.State),
                UnsentMessages.Append(stored?.UnsentMessages, sagaContext.HeldMessages),
                history.Remember(handledKey, settings));
            string? savedVersion;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                savedVersion = await SaveAsync(store, definition.Name, sagaKey, stored, record, cancellationToken);
                attempts.Completed = true;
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
