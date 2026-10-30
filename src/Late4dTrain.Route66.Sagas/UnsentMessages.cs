using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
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

    public static string? Serialize(IReadOnlyList<UnsentMessage> messages)
    {
        return messages.Count == 0 ? null : JsonSerializer.Serialize(messages);
    }

    // Sends a saga's unsent messages in order, each under the identity it was stored with, then clears them: a finished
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
        foreach (var message in JsonSerializer.Deserialize<List<UnsentMessage>>(stored.UnsentMessages!) ?? new List<UnsentMessage>())
        {
            var send = Senders.GetOrAdd((message.Kind, message.Type), CreateSender);
            await send(router, message, cancellationToken);
        }

        try
        {
            if (stored.State is null)
            {
                await store.DeleteAsync(sagaName, sagaKey, stored.Version, cancellationToken);
            }
            else
            {
                await store.UpdateAsync(sagaName, sagaKey, new SagaRecord(stored.State, null, stored.HandledMessageIds), stored.Version, cancellationToken);
            }
        }
        catch (SagaConflictException)
        {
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
