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
public sealed class OutboxDispatcher
{
    private delegate Task Send(JsonElement data, CancellationToken token);
    private readonly ConcurrentDictionary<(string Kind, string Contract), Send> _senders = new();
    private readonly SemaphoreSlim _initialize = new(1, 1);
    private volatile bool _ready;

    private readonly Histogram<double> _lateness;

    internal OutboxDispatcher(IOutboxStore store, OutboxSettings settings, Route66Router router, MessageEnvelopeFactory factory,
        ILogger logger, TimeProvider clock, Route66Metrics metrics)
    {
        Store = store;
        Settings = settings;
        Router = router;
        Logger = logger;
        Clock = clock;
        Operations = metrics.Meter.CreateCounter<long>("route66.outbox.operations", "{operation}");
        _lateness = metrics.Meter.CreateHistogram<double>("route66.outbox.schedule.lateness", "s");
        TypeNames = factory.TypeNames;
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

        await Store.PurgeAsync(Owner, Settings.Retention, Settings.BatchSize, cancellationToken);
        return count;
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
        try
        {
            if (batch.Owner != Owner)
            {
                throw new InvalidOperationException("The store returned another application's outbox batch.");
            }

            using var independent = OutgoingCaptureScope.Suppress();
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

            for (var index = batch.NextIndex; index < messages.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var message = messages[index];
                if (message is null || string.IsNullOrWhiteSpace(message.Id) || string.IsNullOrWhiteSpace(message.CorrelationId))
                {
                    throw new JsonException("Missing outbox message identity.");
                }

                var send = _senders.GetOrAdd((message.Kind, message.Contract), Resolve);
                using (MessageScope.BeginSendingAs(new MessageMetadata(message.Id, message.CorrelationId, message.CausationId)))
                {
                    await send(message.Data, token);
                }

                if (!await Store.AdvanceAsync(batch, index + 1, index + 1 == messages.Length, token))
                {
                    OutboxLog.LeaseLost(Logger, batch.Id);
                    return;
                }
            }

            OutboxLog.Delivered(Logger, batch.Id, messages.Length);
        }
        catch (Exception exception) when (!token.IsCancellationRequested && batch.Owner == Owner)
        {
            OutboxLog.DeliveryFailed(Logger, exception, batch.Id);
            await Store.DeferAsync(batch, Settings.RetryDelay, token);
        }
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
        var type = types.SingleOrDefault(candidate => TypeNames.Get(candidate) == key.Contract)
            ?? throw new InvalidOperationException($"No {key.Kind} route for pending outbox contract '{key.Contract}'.");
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
