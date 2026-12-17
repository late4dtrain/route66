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
    private delegate Task Send(JsonElement data, CancellationToken token);
    private readonly ConcurrentDictionary<(string Kind, string Contract), Send> _senders = new();
    private readonly SemaphoreSlim _initialize = new(1, 1);
    private volatile bool _ready;

    private readonly Histogram<double> _lateness;
    private readonly Counter<long> _failures;
    private readonly Counter<long> _lostLeases;
    private readonly Histogram<long> _attempts;
    private readonly Route66Metrics _metrics;
    private readonly IOutboxRecoveryStore? _recovery;

    internal OutboxDispatcher(IOutboxStore store, OutboxSettings settings, Route66Router router, MessageEnvelopeFactory factory,
        ILogger logger, TimeProvider clock, Route66Metrics metrics)
    {
        if (settings.MaxDeliveryAttempts.HasValue)
        {
            _recovery = store as IOutboxRecoveryStore ??
                throw new InvalidOperationException("MaxDeliveryAttempts requires an IOutboxRecoveryStore.");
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
        OutboxFailure? previous = null;
        if (_recovery is not null && batch.RecoveryData is { } data)
        {
            try
            {
                previous = OutboxFailure.Read(data, batch.Id);
            }
            catch (JsonException exception) when (!token.IsCancellationRequested)
            {
                // A corrupt recovery record must not be overwritten with an empty history.
                OutboxLog.DeliveryFailed(Logger, exception, batch.Id);
                await Store.DeferAsync(batch, Settings.RetryDelay, token);
                return;
            }
            if (previous.QuarantineBeforeSend(batch, Clock.GetUtcNow(), Settings))
            {
                await RecordFailureAsync(batch, cursor, previous, token);
                return;
            }
        }
        string? messageId = null;
        var reason = "invalid_snapshot";
        try
        {
            if (batch.DueAt is { } dueAt)
            {
                _lateness.Record(Math.Max(0, (Clock.GetUtcNow() - dueAt).TotalSeconds));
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
                if (message is null || string.IsNullOrWhiteSpace(message.Id) || string.IsNullOrWhiteSpace(message.CorrelationId) ||
                    message.Data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    throw new JsonException("Missing outbox message identity or body.");
                }

                var key = (message.Kind, message.Contract);
                using (MessageScope.BeginSendingAs(message.RestoreMetadata()))
                {
                    if (Settings.Migrations.TryGetValue(key, out var migration))
                    {
                        var send = migration.Prepare(this, message.Data, token);
                        token.ThrowIfCancellationRequested();
                        reason = "send";
                        await send(token);
                    }
                    else
                    {
                        reason = "route";
                        var send = _senders.GetOrAdd(key, Resolve);
                        reason = "send";
                        await send(message.Data, token);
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
            OutboxLog.DeliveryFailed(Logger, exception, batch.Id);
            if (_recovery is null)
            {
                await Store.DeferAsync(batch, Settings.RetryDelay, token);
                return;
            }
            var failure = OutboxFailure.Record(batch, cursor, messageId, reason, previous, Clock.GetUtcNow(), Settings);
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

        _attempts.Record(failure.Attempts);
        _failures.Add(1, new KeyValuePair<string, object?>("route66.reason", failure.Reason),
            new KeyValuePair<string, object?>("route66.outcome", failure.Quarantined ? "quarantined" : "deferred"));
    }

    private void LeaseLost(OutboxBatch batch)
    {
        Worker.LeaseLost();
        _lostLeases.Add(1);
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

    private Task SendCommandAsync<TCommand>(JsonElement data, CancellationToken token) where TCommand : ICommand =>
        Router.SendAsync(ReadSnapshot<TCommand>(data), token);

    private Task PublishEventAsync<TEvent>(JsonElement data, CancellationToken token) where TEvent : IEvent =>
        Router.PublishAsync(ReadSnapshot<TEvent>(data), token);

    internal T ReadSnapshot<T>(JsonElement data) => data.Deserialize<T>(Settings.Json) is { } message
        ? message : throw new JsonException("The stored message was null.");
}
