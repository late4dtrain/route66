using System.Diagnostics;
using System.Text;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Serializer;
using Late4dTrain.Route66.Querying;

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

    public Task<MessageEnvelope> CreateAsync<TMessage>(
        TMessage message,
        IMessageSerializer serializer,
        CancellationToken cancellationToken = default)
        where TMessage : IMessage =>
        CreateAsync(message, serializer, null, cancellationToken);

    // A broker query needs its identity before admission, even if the operation times out before encoding.
    internal async Task<MessageEnvelope> CreateAsync<TMessage>(
        TMessage message, IMessageSerializer serializer, MessageMetadata? metadata, CancellationToken cancellationToken)
        where TMessage : IMessage
    {
        metadata ??= MessageMetadata.ForNewMessage();
        var data = await serializer.SerializeAsync(message, cancellationToken);

        // The transport's send span when tracing is on, so the message carries the context it was created in.
        var activity = Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current : null;

        return new MessageEnvelope(
            metadata.MessageId,
            Source,
            TypeNames.Get(typeof(TMessage)),
            metadata.Event.OccurredAt ?? DateTimeOffset.UtcNow,
            serializer.ContentType,
            metadata.CorrelationId,
            metadata.CausationId,
            Encoding.UTF8.GetBytes(data),
            activity?.Id,
            activity?.TraceStateString)
        { Event = metadata.Event };
    }

    // The answer to a query received from a broker, for the application that sent it: in the query's conversation,
    // caused by the query, and typed after it; see QueryAnswers. A null result is sent as no data.
    public async Task<MessageEnvelope> CreateAnswerAsync<TResult>(
        MessageEnvelope query,
        TResult result,
        IMessageSerializer serializer,
        CancellationToken cancellationToken = default)
    {
        var data = result is null
            ? ReadOnlyMemory<byte>.Empty
            : Encoding.UTF8.GetBytes(await serializer.SerializeAsync(result, cancellationToken));

        return CreateAnswer(query, QueryAnswers.AnsweredType(query.Type), serializer.ContentType, data);
    }

    // The answer to a query that couldn't be answered, with a QueryFailure as its data.
    public async Task<MessageEnvelope> CreateFailedAnswerAsync(
        MessageEnvelope query,
        string errorType,
        string errorMessage,
        IMessageSerializer serializer,
        CancellationToken cancellationToken = default)
    {
        var data = await serializer.SerializeAsync(new QueryFailure(errorType, errorMessage), cancellationToken);

        return CreateAnswer(query, QueryAnswers.FailedType(query.Type), serializer.ContentType, Encoding.UTF8.GetBytes(data));
    }

    private MessageEnvelope CreateAnswer(MessageEnvelope query, string type, string dataContentType, ReadOnlyMemory<byte> data)
    {
        var activity = Activity.Current is { IdFormat: ActivityIdFormat.W3C } current ? current : null;

        return new MessageEnvelope(
            Guid.NewGuid().ToString(),
            Source,
            type,
            DateTimeOffset.UtcNow,
            dataContentType,
            query.CorrelationId,
            query.Id,
            data,
            activity?.Id,
            activity?.TraceStateString);
    }
}
