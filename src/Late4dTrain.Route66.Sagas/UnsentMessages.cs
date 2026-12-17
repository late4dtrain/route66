using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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
    // for the text stores' candidate filter. Earlier batches omit this field.
    [JsonPropertyOrder(-1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InputReceipt { get; set; }

    public string Kind { get; set; } = string.Empty;

    // The message's .NET type: full name and assembly name, without a version, so an upgrade can still read it.
    public string Type { get; set; } = string.Empty;

    public JsonElement Message { get; set; }
    public string MessageId { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? CausationId { get; set; }
}

internal static class UnsentMessages
{
    private const string CommandKind = "command";
    private const string EventKind = "event";

    private delegate Task Replay(IRoute66Router router, UnsentMessage message, CancellationToken token);
    private static readonly ConditionalWeakTable<IOutgoingRouteCatalog, ConcurrentDictionary<(string Kind, string Type), Replay>> Senders = new();

    public static IOutgoingRouteCatalog RoutesFor(IRoute66Router router) =>
        router as IOutgoingRouteCatalog ?? throw new InvalidOperationException(
            "A saga replay router must expose its registered contracts through IOutgoingRouteCatalog.");

    public static UnsentMessage Command<TCommand>(TCommand command, MessageMetadata metadata) where TCommand : ICommand
    {
        return Create(CommandKind, command, metadata);
    }

    public static UnsentMessage Event<TEvent>(TEvent @event, MessageMetadata metadata) where TEvent : IEvent
    {
        return Create(EventKind, @event, metadata);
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

    private static List<UnsentMessage> Read(string messages)
    {
        var batch = JsonSerializer.Deserialize<List<UnsentMessage>>(messages);
        if (batch is null || batch.Any(message => message is null))
        {
            throw new JsonException("Invalid saga outbox batch.");
        }

        return batch;
    }

    internal static bool MatchesDelivery(string messages, string receiptId, MessageMetadata metadata, SagaHistory history)
    {
        // A Direct callback can append its own sends behind a different delivery.
        // Only the owner of the head can make progress without reordering the queue.
        var batch = Read(messages);
        return batch.Count != 0 && MatchesDelivery(batch[0], receiptId, metadata, history);
    }

    private static bool MatchesDelivery(UnsentMessage message, string receiptId, MessageMetadata metadata, SagaHistory history)
    {
        if (message.InputReceipt is not null)
        {
            return message.InputReceipt == receiptId;
        }

        // Legacy causation IDs lack the producer. With several retained inputs we
        // cannot link a send to one of them safely. Leave it for the resender.
        return message.CausationId == metadata.MessageId && history.MessageIds.Count == 1
            && history.MessageIds[0] == metadata.Identity.HandledKey;
    }

    // Sends a saga's unsent messages in order, each under the identity it was stored with, then clears them: a terminal
    // saga is deleted, any other keeps its state with nothing left to send. A conflict while clearing means another
    // message for the saga loaded it in the meantime, and that one sends them itself, so it is ignored.
    public static async Task SendAndClearAsync(
        ISagaStateStore store,
        IRoute66Router router,
        string sagaName,
        string sagaKey,
        StoredSagaState stored,
        CancellationToken cancellationToken,
        MessageMetadata? recoveryInput = null)
    {
        using var independent = OutgoingCaptureScope.Suppress();
        var catalog = RoutesFor(router);
        var senders = Senders.GetOrCreateValue(catalog);
        while (stored.UnsentMessages is not null)
        {
            var batch = Read(stored.UnsentMessages);
            var sendCount = batch.Count;
            if (recoveryInput is not null)
            {
                var history = SagaHistory.Read(stored);
                sendCount = batch.TakeWhile(message =>
                    MatchesDelivery(message, recoveryInput.Identity.StorageKey, recoveryInput, history)).Count();
                if (sendCount == 0)
                {
                    return;
                }
            }

            var delivery = new OutboxDelivery(store, sagaName, sagaKey);
            using (delivery)
            {
                for (var i = 0; i < sendCount; i++)
                {
                    var message = batch[i];
                    var key = (message.Kind, Type: ReplayName(message.Type));
                    if (!senders.TryGetValue(key, out var send))
                    {
                        send = senders.GetOrAdd(key, CreateSender(catalog, key));
                    }
                    await send(router, message, cancellationToken);
                }
            }

            if (delivery.WasReentered)
            {
                // A nested step may have saved new state and appended messages during the send. Only remove
                // our exact prefix. If another sender already removed it, that sender owns the next batch.
                var latest = await store.FindAsync(sagaName, sagaKey, cancellationToken);
                if (latest?.UnsentMessages is null)
                {
                    return;
                }

                var pending = Read(latest.UnsentMessages);
                var sentIds = batch.Take(sendCount).Select(message => message.MessageId);
                if (!sentIds.SequenceEqual(pending.Take(sendCount).Select(message => message.MessageId)))
                {
                    return;
                }

                batch = pending;
                stored = latest;
            }

            // Preserve both the original tail and anything added by a nested step.
            string? remaining = null;
            if (sendCount < batch.Count)
            {
                batch.RemoveRange(0, sendCount);
                remaining = Serialize(batch);
            }

            try
            {
                if (stored.State is null && remaining is null)
                {
                    await store.DeleteAsync(sagaName, sagaKey, stored.Version, cancellationToken);
                    return;
                }

                var record = new SagaRecord(stored.State, remaining, stored.HandledMessageIds);
                var version = await store.UpdateAsync(sagaName, sagaKey, record, stored.Version, cancellationToken);
                if (remaining is null || recoveryInput is not null)
                {
                    return;
                }

                stored = new StoredSagaState(record.State, remaining, record.HandledMessageIds, version);
            }
            catch (SagaConflictException)
            {
                return;
            }
        }
    }

    private static UnsentMessage Create<TMessage>(string kind, TMessage message, MessageMetadata metadata)
    {
        var messageType = typeof(TMessage);

        return new UnsentMessage
        {
            Kind = kind,
            Type = StoredName(messageType),
            Message = JsonSerializer.SerializeToElement(message, messageType),
            MessageId = metadata.MessageId,
            CorrelationId = metadata.CorrelationId,
            CausationId = metadata.CausationId
        };
    }

    private static string StoredName(Type type) => $"{type.FullName}, {type.Assembly.GetName().Name}";

    // Type.FullName includes assembly versions inside closed generic arguments. A new assembly
    // version must still find the registered route. Keep the stored name unchanged and use the
    // same comparison key for replay and caching, retaining assembly names, culture and tokens.
    private static string ReplayName(string name)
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

    private static Replay CreateSender(IOutgoingRouteCatalog routes, (string Kind, string Type) message)
    {
        var (types, method) = message.Kind switch
        {
            CommandKind => (routes.CommandTypes, nameof(SendCommand)),
            EventKind => (routes.EventTypes, nameof(PublishEvent)),
            _ => throw new JsonException("Unknown saga operation.")
        };
        var type = types.SingleOrDefault(candidate => ReplayName(StoredName(candidate)) == message.Type)
            ?? throw new InvalidOperationException($"Missing {message.Kind} route for saved saga message.");
        return (Replay)typeof(UnsentMessages).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(type).CreateDelegate(typeof(Replay));
    }

    private static async Task SendCommand<TCommand>(IRoute66Router router, UnsentMessage unsent, CancellationToken cancellationToken) where TCommand : ICommand
    {
        var command = unsent.Message.Deserialize<TCommand>()!;
        using (MessageScope.BeginSendingAs(new MessageMetadata(unsent.MessageId, unsent.CorrelationId, unsent.CausationId)))
        {
            await router.SendAsync(command, cancellationToken);
        }
    }

    private static async Task PublishEvent<TEvent>(IRoute66Router router, UnsentMessage unsent, CancellationToken cancellationToken) where TEvent : IEvent
    {
        var @event = unsent.Message.Deserialize<TEvent>()!;
        using (MessageScope.BeginSendingAs(new MessageMetadata(unsent.MessageId, unsent.CorrelationId, unsent.CausationId)))
        {
            await router.PublishAsync(@event, cancellationToken);
        }
    }
}
