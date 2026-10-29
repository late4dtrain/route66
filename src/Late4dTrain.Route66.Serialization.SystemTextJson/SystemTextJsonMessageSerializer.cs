using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Serializer;

namespace Late4dTrain.Route66.Serialization.SystemTextJson;

public class SystemTextJsonMessageSerializer : IMessageSerializer, IMessageDeserializer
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

    public async Task<T> DeserializeAsync<T>(string message, CancellationToken cancellationToken)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(message);
        using var stream = new MemoryStream(bytes);
        var result = await System.Text.Json.JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken);

        if (result == null)
        {
            throw new System.Text.Json.JsonException("Deserialization failed");
        }

        return result;
    }
}
