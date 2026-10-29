namespace Late4dTrain.Route66.Abstractions.Serializer;

public interface IMessageSerializer
{
    // The media type of the serialized message, e.g. "application/json"; sent as the CloudEvents datacontenttype.
    string ContentType { get; }

    Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken);
}
