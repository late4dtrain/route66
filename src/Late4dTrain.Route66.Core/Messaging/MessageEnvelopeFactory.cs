using System.Text;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;

namespace Late4dTrain.Route66.Messaging;

// Shared by every broker transport, so each one sends the same envelope and only maps it to its own message format.
public class MessageEnvelopeFactory
{
    public MessageEnvelopeFactory(Uri source)
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        if (source.OriginalString.Length == 0)
        {
            throw new ArgumentException("The message source can't be empty.", nameof(source));
        }

        Source = source.OriginalString;
    }

    public string Source { get; }

    public async Task<MessageEnvelope> CreateAsync<TMessage>(
        TMessage message,
        IMessageSerializer serializer,
        CancellationToken cancellationToken = default)
        where TMessage : IMessage
    {
        var data = await serializer.SerializeAsync(message, cancellationToken);

        return new MessageEnvelope(
            Guid.NewGuid().ToString(),
            Source,
            MessageTypeNames.Get(typeof(TMessage)),
            DateTimeOffset.UtcNow,
            serializer.ContentType,
            message.CorrelationId.ToString(),
            MessageContext.Current?.MessageId,
            Encoding.UTF8.GetBytes(data));
    }
}
