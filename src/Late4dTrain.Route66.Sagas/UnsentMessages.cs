using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;
using Late4dTrain.Route66.Routing;

namespace Late4dTrain.Route66.Sagas;

// A command or event a saga step sent, stored with the saga until it has gone out. It gets its identity (message id,
// correlation id, causation id) when the step sends it, and keeps it however many times it is sent, so a receiver can
// recognise a repeat.
internal class UnsentMessage
{
    // Store the incoming identity with the actual saved step, even when a
    // decorator changes the payload used to select the saga key. Keep first
    // for the text stores' candidate filter.
    [JsonPropertyOrder(-1)]
    [JsonRequired]
    public string InputReceipt { get; set; } = string.Empty;

    public string Kind { get; set; } = string.Empty;

    // Version 1 stores the wire name. A missing version identifies the original CLR snapshot.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Version { get; set; }
    public string Type { get; set; } = string.Empty;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EventMetadata? Event { get; set; }

    public JsonElement Message { get; set; }
    public string MessageId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? CausationId { get; set; }
}

internal static class UnsentMessages
{
    private const string CommandKind = "command";
    private const string EventKind = "event";

    private delegate Task Replay(IRoute66Router router, UnsentMessage message, Func<JsonElement, object?>? convert, CancellationToken token);
    private static readonly ConditionalWeakTable<IOutgoingRouteCatalog, ConcurrentDictionary<(string Kind, Type Type), Replay>> Senders = new();

    public static IOutgoingRouteCatalog RoutesFor(IRoute66Router router) =>
        router as IOutgoingRouteCatalog ?? throw new InvalidOperationException(
            "A saga replay router must expose its registered contracts through IOutgoingRouteCatalog.");

    public static UnsentMessage Command<TCommand>(TCommand command, MessageMetadata metadata, string inputReceipt,
        string? wireName = null) where TCommand : ICommand
    {
        return Create(CommandKind, command, metadata, inputReceipt, wireName);
    }

    public static UnsentMessage Event<TEvent>(TEvent @event, MessageMetadata metadata, string inputReceipt,
        string? wireName = null) where TEvent : IEvent
    {
        return Create(EventKind, @event, metadata, inputReceipt, wireName);
    }

    private static string? Serialize(IReadOnlyList<UnsentMessage> messages)
    {
        return messages.Count == 0 ? null : JsonSerializer.Serialize(messages);
    }

    public static string? Append(string? pending, IReadOnlyList<UnsentMessage> messages)
    {
        if (pending is null)
        {
            return Serialize(messages);
        }

        if (messages.Count == 0)
        {
            return pending;
        }

        var all = Read(pending);
        all.AddRange(messages);
        return Serialize(all);
    }

    internal static List<UnsentMessage> Read(string messages)
    {
        List<UnsentMessage>? batch;
        try
        {
            batch = JsonSerializer.Deserialize<List<UnsentMessage>>(messages);
        }
        catch (ArgumentException error)
        {
            throw new JsonException("Invalid saga batch encoding or event metadata.", error);
        }
        if (batch is null || batch.Count == 0)
        {
            throw new JsonException("Invalid saga outbox batch.");
        }

        foreach (var message in batch)
        {
            Validate(message);
        }

        return batch;
    }

    // Check the whole batch before sending the first item. An incomplete tail
    // must not cause the prefix to be published again on every retry.
    private static void Validate(UnsentMessage? message)
    {
        if (message is null || message.Version is not (0 or 1) || string.IsNullOrWhiteSpace(message.InputReceipt)
            || !MessageMetadata.IsValidIdentity(message.MessageId, message.CorrelationId, message.CausationId)
            || message.Kind is not (CommandKind or EventKind) || !MessageMetadata.IsValidIdentifier(message.Type)
            || message.Message.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new JsonException("Invalid saga outbox message.");
        }
    }

    // A nested Direct callback can append work behind a different delivery.
    internal static bool MatchesDelivery(string messages, string receiptId) =>
        Read(messages)[0].InputReceipt == receiptId;

    // A successful send advances exactly one message under the version that owned it.
    // Failure after the transport confirmation but before this checkpoint can repeat this ID.
    public static async Task SendAndClearAsync(
        ISagaStateStore store,
        IRoute66Router router,
        string sagaName,
        string sagaKey,
        StoredSagaState stored,
        CancellationToken cancellationToken,
        string? recoveryReceipt = null,
        SagaSettings? settings = null,
        (SagaHistory History, List<UnsentMessage> Messages)? snapshot = null)
    {
        using var independent = OutgoingCaptureScope.Suppress();
        var catalog = RoutesFor(router);
        var contracts = settings?.Contracts ?? new SagaContracts();
        var senders = Senders.GetOrCreateValue(catalog);
        var clock = settings?.Clock ?? TimeProvider.System;
        var (history, batch) = snapshot ?? (SagaHistory.Read(stored), Read(stored.UnsentMessages!));
        while (batch.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var head = batch[0];
            if (recoveryReceipt is not null && head.InputReceipt != recoveryReceipt)
            {
                return;
            }

            if (history.Failure is { } failure)
            {
                var now = clock.GetUtcNow();
                if (failure.MessageId != head.MessageId)
                {
                    throw new JsonException("The saved saga failure belongs to a different pending message.");
                }
                if (!failure.Quarantined && now >= failure.ExpiresAt)
                {
                    failure.RetryAt = null;
                    failure.Code = "max_age";
                    await store.UpdateAsync(sagaName, sagaKey, history.Record(stored.State, stored.UnsentMessages),
                        stored.Version, cancellationToken);
                    settings?.Metrics.Recovery("quarantined");
                }
                if (failure.IsBlocked(now))
                {
                    if (recoveryReceipt is not null)
                    {
                        return;
                    }
                    throw new SagaSendBlockedException(failure.Quarantined, failure.RetryAt);
                }
                settings?.Metrics.RetryAge((now - failure.FirstFailure).TotalSeconds);
            }

            var delivery = new OutboxDelivery(store, sagaName, sagaKey, history, stored.Version, head);
            settings?.Worker.Attempt();
            try
            {
                using (delivery)
                {
                    var (type, convert) = contracts.Resolve(head, catalog);
                    var send = senders.GetOrAdd((head.Kind, type), CreateSender);
                    await send(router, head, convert, cancellationToken);
                }
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                if (settings?.SendRetryPolicy is { } policy && await StillOwnsHeadAsync())
                {
                    var now = clock.GetUtcNow();
                    var failed = history.Failure ??= new SagaSendFailure
                    {
                        Version = 1,
                        MessageId = head.MessageId,
                        FirstFailure = now,
                        ExpiresAt = now + policy.MaxAge
                    };
                    failed.Attempts++;
                    failed.Code = error is JsonException ? "invalid_payload" : "send_failed";
                    failed.RetryAt = failed.Attempts >= policy.MaxAttempts || now + policy.RetryDelay >= failed.ExpiresAt
                        ? null : now + policy.RetryDelay;
                    await store.UpdateAsync(sagaName, sagaKey, history.Record(stored.State, stored.UnsentMessages),
                        stored.Version, cancellationToken);
                    settings.Metrics.Recovery(failed.Quarantined ? "quarantined" : "deferred");
                }
                throw;
            }

            if (!await StillOwnsHeadAsync())
            {
                return;
            }

            history.Failure = null;
            batch.RemoveAt(0);
            var record = history.Record(stored.State, Serialize(batch));
            try
            {
                if (record.State is null && record.UnsentMessages is null && record.MaintenanceAt is null)
                {
                    await store.DeleteAsync(sagaName, sagaKey, stored.Version, cancellationToken);
                    settings?.Worker.Progress(clock.GetUtcNow());
                    return;
                }

                var version = await store.UpdateAsync(sagaName, sagaKey, record, stored.Version, cancellationToken);
                stored = new StoredSagaState(record.State, record.UnsentMessages, record.HandledMessageIds, version, record.MaintenanceAt);
                settings?.Worker.Progress(clock.GetUtcNow());
            }
            catch (SagaConflictException)
            {
                // A competing writer owns the next attempt. Never trim against a newer version.
                return;
            }

            async Task<bool> StillOwnsHeadAsync()
            {
                if (!delivery.WasReentered)
                {
                    return true;
                }

                // A nested Direct step may finish the instance or append to its tail.
                var latest = await store.FindAsync(sagaName, sagaKey, cancellationToken);
                if (latest?.UnsentMessages is null || latest.Version != delivery.Version)
                {
                    return false;
                }
                var current = SagaHistory.Read(latest);
                var pending = Read(latest.UnsentMessages);
                if (current.Owner != history.Owner || current.Endpoint != history.Endpoint || current.InstanceId != delivery.InstanceId ||
                    pending[0].MessageId != head.MessageId || pending[0].InputReceipt != head.InputReceipt ||
                    current.Failure?.Attempts != history.Failure?.Attempts)
                {
                    return false;
                }
                history = current;
                batch = pending;
                stored = latest;
                return true;
            }
        }
    }

    private static UnsentMessage Create<TMessage>(string kind, TMessage message, MessageMetadata metadata, string inputReceipt,
        string? wireName)
    {
        MessageMetadata.ValidateIdentity(metadata.MessageId, metadata.CorrelationId, metadata.CausationId);
        var messageType = typeof(TMessage);

        var pending = new UnsentMessage
        {
            InputReceipt = inputReceipt,
            Kind = kind,
            Version = 1,
            Type = wireName ?? new MessageTypeNames().Get(messageType),
            Event = metadata.Event,
            Message = JsonSerializer.SerializeToElement(message, messageType),
            MessageId = metadata.MessageId,
            CorrelationId = metadata.CorrelationId,
            CausationId = metadata.CausationId
        };
        Validate(pending);
        return pending;
    }

    internal static string StoredName(Type type) => $"{type.FullName}, {type.Assembly.GetName().Name}";

    // Type.FullName includes assembly versions inside closed generic arguments. A new assembly
    // version must still find the registered route. Keep the stored name unchanged and use the
    // same comparison key for replay and caching, retaining assembly names, culture and tokens.
    internal static string ReplayName(string name)
    {
        var start = name.IndexOf("[[", StringComparison.Ordinal);
        if (start < 0)
        {
            return name;
        }

        var end = name.LastIndexOf("]]", StringComparison.Ordinal);
        if (end < start)
        {
            throw new JsonException("Invalid generic saga message type.");
        }

        var arguments = Regex.Replace(name.Substring(start, end - start),
            @", Version=[0-9]{1,5}(\.[0-9]{1,5}){3}(?=, Culture=)", ", Version=0.0.0.0");
        return name.Substring(0, start) + arguments + name.Substring(end);
    }

    private static Replay CreateSender((string Kind, Type Type) message)
    {
        var method = message.Kind switch
        {
            CommandKind => nameof(SendCommand),
            EventKind => nameof(PublishEvent),
            _ => throw new JsonException("Unknown saga operation.")
        };
        return (Replay)typeof(UnsentMessages).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(message.Type).CreateDelegate(typeof(Replay));
    }

    private static async Task SendCommand<TCommand>(IRoute66Router router, UnsentMessage unsent,
        Func<JsonElement, object?>? convert, CancellationToken cancellationToken) where TCommand : ICommand
    {
        var command = SagaContracts.Materialize<TCommand>(unsent.Message, convert, cancellationToken);
        using (MessageScope.BeginSendingAs(MessageMetadata.FromSnapshot(unsent.MessageId, unsent.CorrelationId, unsent.CausationId, unsent.Event)))
        {
            await router.SendAsync(command, cancellationToken);
        }
    }

    private static async Task PublishEvent<TEvent>(IRoute66Router router, UnsentMessage unsent,
        Func<JsonElement, object?>? convert, CancellationToken cancellationToken) where TEvent : IEvent
    {
        var @event = SagaContracts.Materialize<TEvent>(unsent.Message, convert, cancellationToken);
        using (MessageScope.BeginSendingAs(MessageMetadata.FromSnapshot(unsent.MessageId, unsent.CorrelationId, unsent.CausationId, unsent.Event)))
        {
            await router.PublishAsync(@event, cancellationToken);
        }
    }
}
