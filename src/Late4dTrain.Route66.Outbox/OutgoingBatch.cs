using System.Text.Json;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Execution;
using Late4dTrain.Route66.Messaging;

namespace Late4dTrain.Route66.Outbox;

// The record is independent of the transport. Dispatch uses the registered contract and the
// route's normal serializer. The immutable JSON snapshot captures the value at Send/Publish.
internal sealed class StoredMessage
{
    public string Kind { get; set; } = string.Empty;
    public string Contract { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string CorrelationId { get; set; } = string.Empty;
    public string? CausationId { get; set; }
    public JsonElement Data { get; set; }
}

internal sealed class OutgoingBatch : IOutgoingMessageCapture
{
    private readonly List<StoredMessage> _messages = new();
    private readonly MessageTypeNames _names;
    private readonly JsonSerializerOptions _json;
    private bool _closed;

    public OutgoingBatch(MessageTypeNames names, JsonSerializerOptions json)
    {
        _names = names;
        _json = json;
    }

    public void Send<T>(T message, CancellationToken token) where T : ICommand => Enqueue(message, "command", token);
    public void Publish<T>(T message, CancellationToken token) where T : IEvent => Enqueue(message, "event", token);

    private void Enqueue<TMessage>(TMessage message, string kind, CancellationToken token) where TMessage : IMessage
    {
        token.ThrowIfCancellationRequested();
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        var metadata = MessageMetadata.ForNewMessage();
        var snapshot = new StoredMessage
        {
            Kind = kind,
            Contract = _names.Get(typeof(TMessage)),
            Id = metadata.MessageId,
            CorrelationId = metadata.CorrelationId,
            CausationId = metadata.CausationId,
            Data = JsonSerializer.SerializeToElement(message, _json)
        };

        lock (_messages)
        {
            if (_closed)
            {
                throw new InvalidOperationException("The handler's outbox is closed. Await all sends before completing the handler.");
            }

            _messages.Add(snapshot);
        }
    }

    public void Close()
    {
        lock (_messages)
        {
            _closed = true;
        }
    }

    public string? Serialize() => _messages.Count == 0 ? null : JsonSerializer.Serialize(_messages);
}
