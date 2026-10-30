using System.Diagnostics;
using System.Text;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;

namespace Late4dTrain.Route66.Messaging;

// Shared by every broker transport, so each one sends the same envelope and only maps it to its own message format.
public class MessageEnvelopeFactory
{
    public MessageEnvelopeFactory(Uri source)
        : this(source, new MessageTypeNames())
    {
    }

    public MessageEnvelopeFactory(Uri source, MessageTypeNames typeNames)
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
        TypeNames = typeNames ?? throw new ArgumentNullException(nameof(typeNames));
    }

    public string Source { get; }
    public MessageTypeNames TypeNames { get; }

    public async Task<MessageEnvelope> CreateAsync<TMessage>(
        TMessage message,
        IMessageSerializer serializer,
        CancellationToken cancellationToken = default)
        where TMessage : IMessage
    {
        var data = await serializer.SerializeAsync(message, cancellationToken);
        var metadata = MessageMetadata.ForNewMessage();

        // The transport's send span when tracing is on, so the message carries the context it was created in.
        var activity = Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current : null;

        return new MessageEnvelope(
            metadata.MessageId,
            Source,
            TypeNames.Get(typeof(TMessage)),
            DateTimeOffset.UtcNow,
            serializer.ContentType,
            metadata.CorrelationId,
            metadata.CausationId,
            Encoding.UTF8.GetBytes(data),
            activity?.Id,
            activity?.TraceStateString);
    }
}
