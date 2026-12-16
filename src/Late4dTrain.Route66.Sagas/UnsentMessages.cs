using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.Messaging;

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

    private static readonly ConcurrentDictionary<(string Kind, string Type), Func<IRoute66Router, UnsentMessage, CancellationToken, Task>> Senders = new();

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
        // A query can return unrelated candidates. In particular a business
        // payload containing the receipt text is not itself proof of ownership.
        return Read(messages).Any(message => message.InputReceipt is not null
            ? message.InputReceipt == receiptId
            : message.CausationId == metadata.MessageId && history.MessageIds.Contains(metadata.HandledKey));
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
        CancellationToken cancellationToken)
    {
        while (stored.UnsentMessages is not null)
        {
            var batch = Read(stored.UnsentMessages);
            var delivery = new OutboxDelivery(store, sagaName, sagaKey);
            using (delivery)
            {
                foreach (var message in batch)
                {
                    var send = Senders.GetOrAdd((message.Kind, message.Type), CreateSender);
                    await send(router, message, cancellationToken);
                }
            }

            string? remaining = null;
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
                var sentIds = batch.Select(message => message.MessageId);
                if (!sentIds.SequenceEqual(pending.Take(batch.Count).Select(message => message.MessageId)))
                {
                    return;
                }

                pending.RemoveRange(0, batch.Count);
                remaining = Serialize(pending);
                stored = latest;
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
                if (remaining is null)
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
            Type = $"{messageType.FullName}, {messageType.Assembly.GetName().Name}",
            Message = JsonSerializer.SerializeToElement(message, messageType),
            MessageId = metadata.MessageId,
            CorrelationId = metadata.CorrelationId,
            CausationId = metadata.CausationId
        };
    }

    private static Func<IRoute66Router, UnsentMessage, CancellationToken, Task> CreateSender((string Kind, string Type) message)
    {
        var messageType = System.Type.GetType(message.Type, throwOnError: true)!;
        var senderName = message.Kind == CommandKind ? nameof(SendCommand) : nameof(PublishEvent);

        return (Func<IRoute66Router, UnsentMessage, CancellationToken, Task>)typeof(UnsentMessages)
            .GetMethod(senderName, BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(messageType)
            .CreateDelegate(typeof(Func<IRoute66Router, UnsentMessage, CancellationToken, Task>));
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
