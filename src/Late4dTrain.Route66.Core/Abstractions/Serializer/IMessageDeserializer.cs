namespace Late4dTrain.Route66.Abstractions.Serializer;

public interface IMessageDeserializer
{
    Task<T> DeserializeAsync<T>(string message, CancellationToken cancellationToken);
}
