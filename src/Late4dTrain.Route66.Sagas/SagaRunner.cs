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
using Late4dTrain.Route66.Receiving;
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
        CancellationToken cancellationToken,
        SagaDeadlineLease? deadline = null,
        string? expectedKey = null)
        where TSaga : class
        where TState : class, new()
        where TMessage : IMessage
    {
        // A decorator can hide the adapter's IIndependentHandler marker. Both pending
        // and newly saved sends must reach the router before the saga clears them.
        using var independent = OutgoingCaptureScope.Suppress();
        var delivery = context as MessageContext<TMessage>;
        var dispatch = DeliveryInfo.ForContext(context);

        var attempts = dispatch?.GetOrCreateState<StepAttempts>(definition) ?? new StepAttempts();
        if (attempts.Completed)
        {
            return;
        }

        var mapping = definition.MappingFor(typeof(TMessage));
        var sagaKey = mapping.KeyOf(context.Message!);
        if (deadline is not null && sagaKey != expectedKey)
        {
            throw new SagaDeadlineConversionException();
        }
        var step = (ISagaHandler<TState, TMessage>)saga;
        var input = dispatch?.Metadata ?? delivery?.Metadata ?? (context as IMessageMetadataContext)?.Metadata ??
            new MessageMetadata(context.MessageId, context.CorrelationId, context.CausationId);
        MessageMetadata.ValidateIdentity(input.MessageId, input.CorrelationId, input.CausationId);
        if (deadline is null && input.Endpoint != definition.Endpoint)
        {
            throw new InvalidOperationException("The saga mapping belongs to another endpoint.");
        }
        // A Direct ID can equal a broker cache key. Use the transport-qualified
        // receipt for both step deduplication and its pending messages.
        var inputReceipt = input.Identity.StorageKey;

        for (var attempt = 1; ; attempt++)
        {
            var stored = deadline?.Snapshot ?? await store.FindAsync(definition.Name, sagaKey, cancellationToken);
            var history = stored is null
                ? new SagaHistory { Owner = settings.Source, Endpoint = definition.Endpoint }
                : SagaHistory.Read(stored);
            var now = settings.Clock.GetUtcNow();
            if (deadline is not null && (deadline.Expired || stored?.State is null || history.InstanceId != deadline.Deadline.InstanceId ||
                history.Deadlines?.RemoveAll(deadline.Deadline.Owns) != 1))
            {
                throw new SagaConflictException(definition.Name, sagaKey);
            }
            if (attempts.InstanceId is not null && attempts.InstanceId != history.InstanceId)
            {
                // A successful version check on a retry would otherwise apply the old step to a new run.
                SagaLog.SagaInstanceChanged(logger, definition.Name, sagaKey, context.MessageId);
                metrics.Skipped(definition.Name, SagaMetrics.InstanceChanged);
                attempts.Completed = true;
                return;
            }

            if (!history.BelongsTo(settings, definition.Name))
            {
                throw new InvalidOperationException($"The {definition.Name} saga uses a different Route66 source, endpoint or unsupported state version.");
            }

            // A losing insert can join a concurrent start. Once we observe a live instance, even an
            // inline Direct handler called by the pending batch can replace it before we reload.
            if (stored?.State is not null)
            {
                attempts.InstanceId = history.InstanceId;
            }

            // Remember delivery before draining a terminal saga's last message.
            if (stored?.UnsentMessages is null)
            {
                history.Prune(now);
            }
            // Inline continuations can evict the parent from bounded history while its
            // messages are still pending. Each pending receipt also proves a saved step.
            var alreadyHandled = ((stored?.State is not null || stored?.UnsentMessages is not null) &&
                (history.MessageIds.Contains(inputReceipt) || history.StartReceipt == inputReceipt)) ||
                history.Protects(inputReceipt) ||
                (stored?.UnsentMessages is { } pending && UnsentMessages.Read(pending).Exists(message => message.InputReceipt == inputReceipt));

            // Direct handlers can call back into this saga while its outbox is being sent. The outer sender
            // still owns that batch. Save the nested step's messages behind it instead of sending it again.
            var joined = OutboxDelivery.TryJoin(store, definition.Name, sagaKey, stored, history);
            if (stored?.UnsentMessages is not null && joined is null)
            {
                // An earlier step's messages go out before this step runs, so the saga's messages keep their order.
                await UnsentMessages.SendAndClearAsync(store, router, definition.Name, sagaKey, stored, cancellationToken,
                    alreadyHandled ? inputReceipt : null, settings);
                if (!alreadyHandled)
                {
                    if (attempt >= MaxAttempts)
                    {
                        throw new SagaConflictException(definition.Name, sagaKey);
                    }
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
                if (definition.MissingState == SagaMissingState.Reject)
                {
                    throw new DeadLetterMessageException("The required saga instance has not started.");
                }
                if (definition.MissingState == SagaMissingState.Defer)
                {
                    if (!DeferDeliveryException.IsSupported || !input.IsBrokerDelivery)
                    {
                        throw new InvalidOperationException("Deferring a missing saga requires an incoming retry endpoint.");
                    }
                    throw new DeferDeliveryException("saga_missing");
                }
                SagaLog.NoSagaRunning(logger, typeof(TMessage).FullName, context.MessageId, definition.Name, sagaKey);
                metrics.Skipped(definition.Name, SagaMetrics.NotRunning);
                attempts.Completed = true;
                return;
            }

            if (isNew)
            {
                if (history.Markers?.Exists(marker => !marker.AllowKeyReuse) == true)
                {
                    throw new InvalidOperationException("The previous saga still owns this key.");
                }
                history.MessageIds.Clear();
                history.StartReceipt = definition.CompletionRetention.HasValue ? inputReceipt : null;
                history.InstanceId = Guid.NewGuid().ToString("N");
            }

            var state = stored?.State is null ? new TState() : definition.ReadState(stored.State, history.StateVersion, cancellationToken);
            var sagaContext = new SagaContext<TState, TMessage>(context, router, sagaKey, state, isNew, input,
                settings.Contracts, history, definition.Mappings, store is ISagaMaintenanceQuery);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await step.HandleAsync(sagaContext, cancellationToken);
            }
            finally
            {
                sagaContext.Close();
            }
            cancellationToken.ThrowIfCancellationRequested();
            sagaContext.ApplyLifecycleRole(mapping.Role);

            history.StateVersion = definition.StateVersion;
            history.Track(inputReceipt, settings);
            if (sagaContext.IsTerminal)
            {
                history.Complete(settings.Clock.GetUtcNow(), definition.CompletionRetention, definition.AllowKeyReuse);
            }
            var record = history.Record(sagaContext.IsTerminal ? null : JsonSerializer.Serialize(sagaContext.State),
                UnsentMessages.Append(stored?.UnsentMessages, sagaContext.HeldMessages));
            string? savedVersion;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (deadline is not null)
                {
                    await deadline.StopAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                savedVersion = await SaveAsync(store, definition.Name, sagaKey, stored, record, cancellationToken, deadline?.Version);
                if (savedVersion is not null)
                {
                    joined?.Transfer(savedVersion, history.InstanceId);
                }
                attempts.Completed = true;
                if (deadline is not null)
                {
                    deadline.Committed = true;
                    settings.Worker.Progress(settings.Clock.GetUtcNow());
                    settings.Metrics.Recovery("deadline_executed");
                }
            }
            catch (SagaConflictException) when (deadline is null && attempt < MaxAttempts)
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
                    var saved = new StoredSagaState(record.State, record.UnsentMessages, record.HandledMessageIds, savedVersion, record.MaintenanceAt);
                    await UnsentMessages.SendAndClearAsync(store, router, definition.Name, sagaKey, saved, cancellationToken, settings: settings);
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
        CancellationToken cancellationToken,
        string? renewedVersion = null)
    {
        if (record.State is null && record.UnsentMessages is null && record.MaintenanceAt is null)
        {
            if (stored is not null)
            {
                await store.DeleteAsync(sagaName, sagaKey, renewedVersion ?? stored.Version, cancellationToken);
            }

            return null;
        }

        return stored is null
            ? await store.InsertAsync(sagaName, sagaKey, record, cancellationToken)
            : await store.UpdateAsync(sagaName, sagaKey, record, renewedVersion ?? stored.Version, cancellationToken);
    }
}
