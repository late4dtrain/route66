using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Sagas;

// A committed receipt or cache entry permits recovery of this delivery's
// pending sends only. The business step and its key selector never run here.
internal sealed class SagaMessageRecovery<TSaga, TState, TMessage> : IDuplicateRecovery<TMessage>
    where TSaga : class
    where TState : class, new()
    where TMessage : IMessage
{
    private const int FallbackCandidateLimit = 100;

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

    public async Task RecoverAsync(DeliveryInfo delivery, CancellationToken token)
    {
        var metadata = delivery.Metadata;
        var name = _definition.Name;
        var receipt = metadata.Identity.StorageKey;
        var keys = await PendingKeysAsync(name, receipt, token);
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            // Cleanup or another delivery may already have replaced the record.
            var stored = await _store.FindAsync(name, key, token);
            if (stored?.UnsentMessages is null)
            {
                continue;
            }

            SagaHistory history;
            try
            {
                history = SagaHistory.Read(stored);
                if (!history.BelongsTo(_settings.Source)
                    || !UnsentMessages.MatchesDelivery(stored.UnsentMessages, receipt, metadata, history))
                {
                    continue;
                }
            }
            catch (Exception error) when (error is JsonException or ArgumentException { InnerException: EncoderFallbackException })
            {
                // An unreadable candidate has no provable link to this delivery.
                // Leave it to the hosted resender to report and handle.
                continue;
            }

            if (!OutboxDelivery.TryJoin(_store, name, key))
            {
                using var independent = OutgoingCaptureScope.Suppress();
                var pending = history.ForDelivery(stored, _settings.Source);
                await UnsentMessages.SendAndClearAsync(_store, _router, name, key, pending, token, recoveryInput: metadata);
            }
        }
    }

    private async Task<IEnumerable<string>> PendingKeysAsync(string name, string receipt, CancellationToken token)
    {
        if (_store is ISagaPendingDeliveryQuery query)
        {
            return await query.FindPendingKeysAsync(name, receipt, token);
        }

        // Older stores have no receipt lookup. Check one bounded page without
        // the age threshold and leave the rest to the hosted resender.
        var pending = _store is ISagaOutboxQuery scoped
            ? await scoped.FindWithUnsentMessagesAsync(new[] { name }, DateTimeOffset.MaxValue, FallbackCandidateLimit, token)
            : await _store.FindWithUnsentMessagesAsync(DateTimeOffset.MaxValue, FallbackCandidateLimit, token);
        return pending.Take(FallbackCandidateLimit).Where(saga => saga.SagaName == name).Select(saga => saga.SagaKey);
    }
}
