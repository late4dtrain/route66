namespace Late4dTrain.Route66.Abstractions.Serializer;

public interface IMessageSerializer
{
    Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken);
}
