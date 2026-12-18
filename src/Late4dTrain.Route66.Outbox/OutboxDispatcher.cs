using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Diagnostics.Metrics;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Diagnostics;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Routing;
using Microsoft.Extensions.Logging;

namespace Late4dTrain.Route66.Outbox;

/// <summary>Dispatches committed batches for this application. Safe to run alongside other replicas.</summary>
public sealed class OutboxDispatcher : IWorkProbe
{
    private delegate Task Send(JsonElement data, CancellationToken admission, CancellationToken token);
    private readonly ConcurrentDictionary<(string Kind, string Contract), Send> _senders = new();
    private readonly SemaphoreSlim _initialize = new(1, 1);
    private volatile bool _ready;

    private readonly Histogram<double> _lateness;
    private readonly Counter<long> _failures;
    private readonly Counter<long> _lostLeases;
    private readonly Histogram<long> _attempts;
    private readonly Route66Metrics _metrics;
    private readonly IOutboxRecoveryStore? _recovery;
    private readonly IOutboxLeaseStore? _leases;

    internal OutboxDispatcher(IOutboxStore store, OutboxSettings settings, Route66Router router, MessageEnvelopeFactory factory,
        ILogger logger, TimeProvider clock, Route66Metrics metrics)
    {
        if (settings.MaxDeliveryAttempts.HasValue)
        {
            _recovery = store as IOutboxRecoveryStore ??
                throw new InvalidOperationException("MaxDeliveryAttempts requires an IOutboxRecoveryStore.");
        }
        if (settings.DeliveryTimeout.HasValue)
        {
            _leases = store as IOutboxLeaseStore ??
                throw new InvalidOperationException("DeliveryTimeout and MaxDeliveryAttempts require an IOutboxLeaseStore.");
        }
        Store = store;
        Settings = settings;
        Router = router;
        Logger = logger;
        Clock = clock;
        _metrics = metrics;
        Worker = new WorkerProbe("outbox", settings.PollInterval);
        Operations = metrics.Meter.CreateCounter<long>("route66.outbox.operations", "{operation}");
        _lateness = metrics.Meter.CreateHistogram<double>("route66.outbox.schedule.lateness", "s");
        _failures = metrics.Meter.CreateCounter<long>("route66.outbox.delivery.failures", "{failure}");
        _lostLeases = metrics.Meter.CreateCounter<long>("route66.outbox.leases.lost", "{lease}");
        _attempts = metrics.Meter.CreateHistogram<long>("route66.outbox.delivery.attempts", "{attempt}");
        TypeNames = factory.TypeNames;
        foreach (var (key, migration) in settings.Migrations)
        {
            ValidateRoute(key.Kind, migration.Target);
            var routes = key.Kind == "event" ? Router.EventTypes : Router.CommandTypes;
            if (routes.Any(type => TypeNames.GetDeclaredName(type) == key.Contract))
                throw new InvalidOperationException($"The saved {key.Kind} name '{key.Contract}' is still an active route.");
        }
        Owner = DeliveryIdentity.ConsumerKey(factory.Source);
        _ready = !settings.EnsureCreated;
    }

    internal string Owner { get; }
    internal IOutboxStore Store { get; }
    internal OutboxSettings Settings { get; }
    internal Route66Router Router { get; }
    internal ILogger Logger { get; }
    internal MessageTypeNames TypeNames { get; }
    internal TimeProvider Clock { get; }
    internal Counter<long> Operations { get; }
    internal WorkerProbe Worker { get; }
    string IWorkProbe.Kind => Worker.Kind;

    async Task<WorkSample?> IWorkProbe.ReadAsync(DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Store is IOutboxWorkQuery query ? await query.ReadWorkAsync(Owner, Settings.Retention, token) : null;
    }

    internal async Task EnsureReadyAsync(CancellationToken token)
    {
        if (_ready)
        {
            return;
        }

        await _initialize.WaitAsync(token);
        try
        {
            if (!_ready)
            {
                await Store.InitializeAsync(token);
                _ready = true;
            }
        }
        finally
        {
            _initialize.Release();
        }
    }

    /// <summary>Attempt up to BatchSize due batches and purge expired receipts. Returns the number of batches claimed.</summary>
    public async Task<int> DrainAsync(CancellationToken cancellationToken = default)
    {
        var count = await DispatchDueAsync(cancellationToken);
        await PurgePageAsync(Settings.BatchSize, cancellationToken);
        return count;
    }

    internal async Task<int> DispatchDueAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureReadyAsync(cancellationToken);
        var count = 0;
        while (count < Settings.BatchSize)
        {
            var batch = await Store.ClaimAsync(Owner, null, Settings.LeaseDuration, cancellationToken);
            if (batch is null)
            {
                break;
            }

            count++;
            await DeliverAsync(batch, cancellationToken);
        }

        return count;
    }

    internal async Task<int> PurgePageAsync(int pageSize, CancellationToken token)
    {
        var start = Clock.GetTimestamp();
        try
        {
            var purged = await Store.PurgeAsync(Owner, Settings.Retention, pageSize, token);
            if (purged > 0) Worker.Progress(Clock.GetUtcNow(), purged);
            return purged;
        }
        finally
        {
            _metrics.RecordPurgeDuration(Worker.Kind, Clock.GetElapsedTime(start));
        }
    }

    // Commit is the boundary for success. Even an unsuccessful claim leaves durable work for the worker.
    internal async Task TryDispatchAsync(string id, CancellationToken token)
    {
        try
        {
            var batch = await Store.ClaimAsync(Owner, id, Settings.LeaseDuration, token);
            if (batch is not null)
            {
                await DeliverAsync(batch, token);
            }
        }
        catch (Exception exception)
        {
            OutboxLog.DeliveryFailed(Logger, exception, id);
        }
    }

    private async Task DeliverAsync(OutboxBatch batch, CancellationToken token)
    {
        if (batch.Owner != Owner)
        {
            throw new InvalidOperationException("The store returned another application's outbox batch.");
        }

        Worker.Attempt();
        using var independent = OutgoingCaptureScope.Suppress();
        var cursor = batch.NextIndex;
        var lease = _leases is null ? null : new OutboxDeliveryLease(this, batch, _leases);
        OutboxFailure? previous = null;
        OutboxFailure? unresolved = null;
        try
        {
            if (_recovery is not null && batch.RecoveryData is { } data)
                previous = OutboxFailure.Read(data, batch.Id);
            if (batch.AttemptData is { } marker)
            {
                if (_recovery is null) throw new JsonException("Restore MaxDeliveryAttempts before reconciling an outbox attempt.");
                unresolved = lease!.Abandoned(marker, previous);
            }
        }
        catch (JsonException exception) when (!token.IsCancellationRequested)
        {
            // Preserve both recovery and attempt evidence for operator repair.
            OutboxLog.DeliveryFailed(Logger, exception, batch.Id);
            await Store.DeferAsync(batch, Settings.RetryDelay, token);
            return;
        }
        if (unresolved is not null || previous?.QuarantineBeforeSend(batch, Clock.GetUtcNow(), Settings) == true)
        {
            await RecordFailureAsync(batch, cursor, unresolved ?? previous!, token);
            return;
        }
        string? messageId = null;
        DateTimeOffset? unresolvedSince = null;
        var reason = "invalid_snapshot";
        try
        {
            if (batch.DueAt is { } dueAt)
            {
                var seconds = Math.Max(0, (Clock.GetUtcNow() - dueAt).TotalSeconds);
                try { _lateness.Record(seconds); }
                catch (Exception) { }
            }
            var messages = JsonSerializer.Deserialize<StoredMessage[]>(batch.Payload);
            if (messages is null || batch.NextIndex < 0 || batch.NextIndex >= messages.Length ||
                (batch.DueAt.HasValue && messages.Length != 1))
            {
                throw new JsonException("Invalid outbox batch or position.");
            }

            for (; cursor < messages.Length; cursor++)
            {
                token.ThrowIfCancellationRequested();
                reason = "invalid_snapshot";
                var message = messages[cursor];
                messageId = message?.Id;
                if (message is null || !MessageMetadata.IsValidIdentity(message.Id, message.CorrelationId, message.CausationId) ||
                    message.Data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    throw new JsonException("Missing outbox message identity or body.");
                }

                var key = (message.Kind, message.Contract);
                using (MessageScope.BeginSendingAs(message.RestoreMetadata()))
                {
                    Func<CancellationToken, CancellationToken, Task> publish;
                    if (Settings.Migrations.TryGetValue(key, out var migration))
                    {
                        // Run application conversion under the same marker, renewal and timeout as publication.
                        publish = (admission, ct) =>
                        {
                            var send = migration.Prepare(this, message.Data, admission);
                            admission.ThrowIfCancellationRequested();
                            return send(ct);
                        };
                    }
                    else
                    {
                        reason = "route";
                        var send = _senders.GetOrAdd(key, Resolve);
                        publish = (admission, ct) => send(message.Data, admission, ct);
                    }
                    token.ThrowIfCancellationRequested();
                    reason = "send";
                    if (lease is null)
                    {
                        await publish(token, token);
                    }
                    else
                    {
                        var outcome = await lease.SendAsync(cursor, message.Id, publish, token);
                        if (outcome == OutboxDeliveryLease.Outcome.Lost)
                        {
                            LeaseLost(batch);
                            return;
                        }
                        if (outcome == OutboxDeliveryLease.Outcome.TimedOut)
                        {
                            reason = "delivery_unknown";
                            unresolvedSince = lease.AttemptStartedAt;
                            throw new TimeoutException("The outbox send exceeded its delivery timeout.");
                        }
                    }
                }

                reason = "checkpoint";
                if (!await Store.AdvanceAsync(batch, cursor + 1, cursor + 1 == messages.Length, token))
                {
                    LeaseLost(batch);
                    return;
                }
                Worker.Progress(Clock.GetUtcNow());
            }

            OutboxLog.Delivered(Logger, batch.Id, messages.Length);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            // Keep converter failures distinct from broker errors without exposing customer data.
            if (exception is OutboxMigration.ConversionFailure)
            {
                reason = "invalid_snapshot";
                exception = new JsonException("The saved outbox message could not be converted.");
            }
            OutboxLog.DeliveryFailed(Logger, exception, batch.Id);
            if (_recovery is null)
            {
                await Store.DeferAsync(batch, Settings.RetryDelay, token);
                return;
            }
            var failure = OutboxFailure.Record(batch, cursor, messageId, reason, previous, Clock.GetUtcNow(), Settings, unresolvedSince);
            await RecordFailureAsync(batch, cursor, failure, token);
        }
    }

    private async Task RecordFailureAsync(OutboxBatch batch, int cursor, OutboxFailure failure, CancellationToken token)
    {
        if (!await _recovery!.TryFailAsync(batch, cursor, JsonSerializer.Serialize(failure),
            failure.Quarantined ? failure.Revision : null, Settings.RetryDelay, token))
        {
            LeaseLost(batch);
            return;
        }

        // Listener callbacks must not change durable progress or stop the next claim.
        try { _attempts.Record(failure.Attempts); }
        catch (Exception) { }
        try
        {
            _failures.Add(1, new KeyValuePair<string, object?>("route66.reason", failure.Reason),
                new KeyValuePair<string, object?>("route66.outcome", failure.Quarantined ? "quarantined" : "deferred"));
        }
        catch (Exception) { }
    }

    private void LeaseLost(OutboxBatch batch)
    {
        Worker.LeaseLost();
        try { _lostLeases.Add(1); }
        catch (Exception) { }
        OutboxLog.LeaseLost(Logger, batch.Id);
    }

    internal string ValidateRoute(string kind, Type contract)
    {
        var routes = kind == "command" ? Router.CommandTypes : Router.EventTypes;
        if (!routes.Contains(contract))
        {
            throw new InvalidOperationException($"No route found for {kind} type {contract.FullName}");
        }

        // Check the same wire-name lookup as replay before committing application data.
        var name = TypeNames.Get(contract);
        _senders.GetOrAdd((kind, name), Resolve);
        return name;
    }

    // Resolve solely against registered routes. Never load an arbitrary CLR type from persisted data.
    private Send Resolve((string Kind, string Contract) key)
    {
        var (types, method) = key.Kind switch
        {
            "command" => (Router.CommandTypes, nameof(SendCommandAsync)),
            "event" => (Router.EventTypes, nameof(PublishEventAsync)),
            _ => throw new JsonException("Unknown outbox operation.")
        };
        var type = types.SingleOrDefault(candidate => TypeNames.GetDeclaredName(candidate) == key.Contract)
            ?? throw new InvalidOperationException($"No {key.Kind} route for pending outbox contract '{key.Contract}'.");
        // Reserve only the contract being replayed. Unrelated Direct routes may share a name.
        _ = TypeNames.Get(type);
        return (Send)typeof(OutboxDispatcher).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(type).CreateDelegate(typeof(Send), this);
    }

    private Task SendCommandAsync<TCommand>(JsonElement data, CancellationToken admission, CancellationToken token) where TCommand : ICommand
    {
        var message = ReadSnapshot<TCommand>(data);
        admission.ThrowIfCancellationRequested();
        return Router.SendAsync(message, token);
    }

    private Task PublishEventAsync<TEvent>(JsonElement data, CancellationToken admission, CancellationToken token) where TEvent : IEvent
    {
        var message = ReadSnapshot<TEvent>(data);
        admission.ThrowIfCancellationRequested();
        return Router.PublishAsync(message, token);
    }

    internal T ReadSnapshot<T>(JsonElement data) => data.Deserialize<T>(Settings.Json) is { } message
        ? message : throw new JsonException("The stored message was null.");
}
