using System.Diagnostics.Metrics;
using System.Text.Json;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Receiving;
using Late4dTrain.Route66.Recoverability;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Recovery;

/// <summary>Hands off failed broker deliveries and drains persisted work without republishing to a broker.</summary>
public sealed partial class RecoveryDispatcher : IBrokerRecovery
{
    private readonly IRecoveryStore _store;
    private readonly IReadOnlyDictionary<string, BrokerEndpoint> _endpoints;
    private readonly RecoveryPolicy _policy;
    private readonly RecoverabilityPolicy _backoff;
    private readonly TimeProvider _clock;
    private readonly string _consumer;
    private readonly string _owner;
    private readonly ILogger _logger;
    private readonly Counter<long> _outcomes;
    private readonly Histogram<double> _age;
    private readonly SemaphoreSlim _setup = new(1, 1);
    private volatile bool _ready;
    private DateTimeOffset Now => _clock.GetUtcNow();

    internal RecoveryDispatcher(IRecoveryStore store, IEnumerable<BrokerEndpoint> endpoints, RecoveryPolicy policy,
        MessageEnvelopeFactory factory, TimeProvider clock, Route66Metrics metrics, ILogger logger, bool allowVolatile)
    {
        if (!store.IsDurable && !allowVolatile)
        {
            throw new InvalidOperationException("Broker handoff requires durable storage. Use the explicit test store only in tests.");
        }

        _endpoints = endpoints.ToDictionary(x => x.Id, StringComparer.Ordinal);
        _store = store;
        _consumer = factory.Source;
        _owner = DeliveryIdentity.ConsumerKey(_consumer);
        _policy = policy.Snapshot();
        Worker = new WorkerProbe("recovery", _policy.PollInterval);
        _backoff = _policy.Backoff();
        _clock = clock;
        _logger = logger;
        _ready = !policy.EnsureCreated;
        _outcomes = metrics.Meter.CreateCounter<long>("route66.recovery.operations", "{operation}");
        _age = metrics.Meter.CreateHistogram<double>("route66.recovery.oldest_due", "s");
    }

    internal async Task InitializeAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_ready) return;
        await _setup.WaitAsync(token);
        try
        {
            if (!_ready)
            {
                await _store.InitializeAsync(token);
                _ready = true;
            }
        }
        finally
        {
            _setup.Release();
        }
    }

    private void Count(string outcome)
    {
        // Keep a failing listener out of the handoff and lease state machine.
        try { _outcomes.Add(1, new KeyValuePair<string, object?>("route66.outcome", outcome)); }
        catch (Exception) { }
    }

    private async Task<RecoveryRow?> FindAsync(string key, CancellationToken token)
    {
        var row = await _store.FindAsync(_owner, key, token);
        if (row is not null && (row.Owner != _owner || row.Key != key))
            throw new InvalidOperationException("The store returned a delivery outside the requested identity.");
        return row;
    }

    private void Validate(BrokerEndpoint endpoint)
    {
        if (!_endpoints.TryGetValue(endpoint.Id, out var registered) || registered.Binding != endpoint.Binding ||
            !ReferenceEquals(registered.Processor, endpoint.Processor))
        {
            throw new InvalidOperationException("The broker endpoint is not registered for this consumer.");
        }
    }

    public async Task<ReceiveResult> ProcessAsync(BrokerEndpoint endpoint, MessageEnvelope envelope, CancellationToken token = default)
    {
        Validate(endpoint);
        token.ThrowIfCancellationRequested();
        if (!SavedDelivery.HasRequiredMetadata(envelope))
            return ReceiveResult.Rejected("The delivery is missing required message metadata.");
        if (!endpoint.Processor.IsRecoverable(envelope))
        {
            return await endpoint.Processor.ProcessAsync(envelope, token);
        }

        await InitializeAsync(token);
        var key = SavedDelivery.KeyFor(_consumer, endpoint.Id, envelope);
        var existing = await FindAsync(key, token);
        if (existing is not null)
        {
            await CheckCopyAsync(endpoint, envelope, existing, token);
            token.ThrowIfCancellationRequested();
            return ReceiveResult.Handled;
        }

        try
        {
            return await endpoint.Processor.ProcessWithDeferralAsync(envelope, token);
        }
        catch (RetryableDeliveryException error)
        {
            token.ThrowIfCancellationRequested();
            var item = Capture(endpoint, envelope, envelope.Data, error.ReasonCode);
            await InsertAsync(endpoint, item, RecoveryStatus.Pending, token);
            token.ThrowIfCancellationRequested();
            return ReceiveResult.Handled;
        }
    }

    public async Task ImportAsync(BrokerEndpoint endpoint, MessageEnvelope? envelope, string opaqueReference,
        ReadOnlyMemory<byte> body, CancellationToken token = default)
    {
        Validate(endpoint);
        await InitializeAsync(token);
        if (envelope is not null && !SavedDelivery.HasRequiredMetadata(envelope)) envelope = null;
        if (envelope is null && string.IsNullOrWhiteSpace(opaqueReference))
        {
            throw new ArgumentException("An unreadable delivery requires a stable source reference.", nameof(opaqueReference));
        }
        var item = Capture(endpoint, envelope, envelope?.Data ?? body, envelope is null ? "unreadable" : "dead_letter");
        item.Reference = SavedDelivery.Hash("reference:v1", opaqueReference);
        await InsertAsync(endpoint, item, RecoveryStatus.Quarantined, token);
        token.ThrowIfCancellationRequested();
    }

    private SavedDelivery Capture(BrokerEndpoint endpoint, MessageEnvelope? envelope, ReadOnlyMemory<byte> body, string code)
    {
        if (body.Length > _policy.MaxBodyBytes)
        {
            throw new InvalidOperationException("The delivery exceeds the recovery body limit.");
        }
        var now = Now;
        if (envelope is not null) envelope = endpoint.Processor.ForStorage(envelope);
        // Row serialization copies the body synchronously before yielding to any store operation.
        return new SavedDelivery
        {
            Version = 1,
            EndpointId = endpoint.Id,
            Binding = endpoint.Binding,
            Consumer = _consumer,
            Envelope = envelope,
            MetadataDigest = envelope is null ? null : SavedDelivery.MetadataHash(envelope),
            BodyDigest = SavedDelivery.Digest(body),
            UnreadableBody = envelope is null ? body.ToArray() : null,
            FirstFailure = now,
            BudgetStart = now,
            ErrorCode = code
        };
    }

    private async Task InsertAsync(BrokerEndpoint endpoint, SavedDelivery item, RecoveryStatus status, CancellationToken token)
    {
        var row = item.Row(status, status == RecoveryStatus.Pending ? Due(item, item.FirstFailure) : 0);
        if (await _store.TryWriteAsync(row, null, null, token))
        {
            Count(status == RecoveryStatus.Pending ? "deferred" : "quarantined");
            return;
        }

        // A racing reservation may have committed, or the previous write may have lost its reply.
        var prior = await FindAsync(row.Key, token)
            ?? throw new InvalidOperationException("Recovery handoff could not be confirmed.");
        if (item.Envelope is null)
        {
            var saved = SavedDelivery.Read(prior);
            if (saved.Reference != item.Reference || saved.BodyDigest != item.BodyDigest)
                throw new InvalidOperationException("Conflicting dead letter reference.");
            return;
        }
        if (item.Conflict)
        {
            if (!SavedDelivery.Read(prior).Matches(endpoint, item.Envelope))
                throw new InvalidOperationException("Conflicting recovery content.");
            return;
        }
        await CheckCopyAsync(endpoint, item.Envelope, prior, token);
    }

    private async Task CheckCopyAsync(BrokerEndpoint endpoint, MessageEnvelope envelope, RecoveryRow row, CancellationToken token)
    {
        var saved = SavedDelivery.Read(row);
        if (saved.Matches(endpoint, envelope))
        {
            Count("duplicate");
            return;
        }

        // Keep the original and its lease intact. An ambiguous copy can never resume automatically.
        var conflict = Capture(endpoint, envelope, envelope.Data, "identity_conflict");
        conflict.Conflict = true;
        await InsertAsync(endpoint, conflict, RecoveryStatus.Quarantined, token);
    }

    private string? Blocked(SavedDelivery delivery)
    {
        if (delivery.Conflict) return "identity_conflict";
        if (delivery.Envelope is null) return "unreadable";
        if (!_endpoints.TryGetValue(delivery.EndpointId, out var endpoint)) return "endpoint_missing";
        if (delivery.Binding != endpoint.Binding) return "binding_changed";
        return endpoint.Processor.IsRecoverable(delivery.Envelope) ? null : "contract_missing";
    }

    private RecoverySummary Summarize(RecoveryRow row)
    {
        try
        {
            var item = SavedDelivery.Read(row);
            return new RecoverySummary(row, item, row.Status == RecoveryStatus.Completed ? null : Blocked(item));
        }
        catch (JsonException)
        {
            return new RecoverySummary(row);
        }
    }

    public async Task<IReadOnlyList<RecoverySummary>> ListAsync(string? after = null, int limit = 100, CancellationToken token = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        await InitializeAsync(token);
        var page = await _store.ScanAsync(_owner, RecoveryScan.All, Now.UtcDateTime.Ticks, after, limit, token);
        var results = new List<RecoverySummary>();
        foreach (var entry in page)
        {
            if (entry.Owner != _owner) continue;
            var row = await FindAsync(entry.Key, token);
            if (row is not null) results.Add(Summarize(row));
        }
        return results;
    }

    public async Task<RecoverySummary?> PreviewAsync(string key, CancellationToken token = default)
    {
        await InitializeAsync(token);
        var row = await FindAsync(key, token);
        return row is null ? null : Summarize(row);
    }

    public Task<RecoveryAudit> ResumeAsync(string key, string revision, string operationId, string reason, CancellationToken token = default) =>
        ResumeCoreAsync(null, null, key, revision, operationId, reason, token);

    private async Task<RecoveryAudit> ResumeCoreAsync(string? endpointId, string? operatorId, string key,
        string revision, string operationId, string reason, CancellationToken token)
    {
        if (!ValidAuditText(operationId, 128))
            throw new ArgumentException("A short, stable operation ID is required.", nameof(operationId));
        if (!ValidAuditText(reason, 256))
            throw new ArgumentException("A short reason is required.", nameof(reason));
        await InitializeAsync(token);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var row = (endpointId is null ? await FindAsync(key, token) : await FindEndpointAsync(endpointId, key, null, token))
                ?? throw new InvalidOperationException("No such delivery for this consumer.");
            var item = SavedDelivery.Read(row);
            if (endpointId is not null && item.EndpointId != endpointId)
                throw new InvalidOperationException("No such delivery for this consumer.");
            var previous = item.Audit.SingleOrDefault(x => x.OperationId == operationId);
            if (previous is not null)
            {
                if (previous.PreviousRevision != revision || previous.Reason != reason || previous.OperatorId != operatorId)
                    throw new InvalidOperationException("That operation ID was used for another request.");
                return previous;
            }
            if (row.Revision != revision || row.Status != RecoveryStatus.Quarantined || Blocked(item) is not null)
                throw new InvalidOperationException("The delivery is stale, blocked or not quarantined.");

            var now = Now;
            // A lagging operator replica cannot start the next budget before the
            // previous one. Such a record can appear to predate its own failure.
            if (now < item.BudgetStart) now = item.BudgetStart;
            var audit = new RecoveryAudit(operationId, reason, revision, Guid.NewGuid().ToString("N"), now, item.Attempts, item.ErrorCode)
            {
                OperatorId = operatorId
            };
            item.Audit.Add(audit);
            item.BudgetStart = now;
            item.Attempts = 0;
            var next = item.Row(RecoveryStatus.Pending, now.UtcDateTime.Ticks, audit.Revision);
            token.ThrowIfCancellationRequested();
            if (await _store.TryWriteAsync(next, revision, null, token))
            {
                Count("resumed");
                return audit;
            }
        }
        throw new InvalidOperationException("The recovery record changed during resume.");
    }

    private long Due(SavedDelivery item, DateTimeOffset now)
    {
        var delay = _backoff.DelayFor(item.Attempts + 1);
        var next = now.AddTicks(Math.Max(TimeSpan.TicksPerMillisecond, delay.Ticks));
        return Math.Min(next.UtcDateTime.Ticks, (item.BudgetStart + _policy.MaxAge).UtcDateTime.Ticks);
    }
}
