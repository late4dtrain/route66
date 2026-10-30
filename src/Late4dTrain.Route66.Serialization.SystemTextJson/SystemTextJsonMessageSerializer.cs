using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Serializer;

namespace Late4dTrain.Route66.Serialization.SystemTextJson;

public class SystemTextJsonMessageSerializer : IMessageSerializer
{
    public string ContentType => "application/json";

    public async Task<string> SerializeAsync<T>(T message, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await System.Text.Json.JsonSerializer.SerializeAsync(stream, message, cancellationToken: cancellationToken);
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    public Task<object> DeserializeAsync(ReadOnlyMemory<byte> data, Type messageType, CancellationToken cancellationToken)
    {
        var message = System.Text.Json.JsonSerializer.Deserialize(data.Span, messageType)
            ?? throw new System.Text.Json.JsonException($"The data is null, not a {messageType.FullName}.");

        return Task.FromResult(message);
    }
}
