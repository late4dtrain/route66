# System.Text.Json message bodies

`Late4dTrain.Route66.Serialization.SystemTextJson` provides `SystemTextJsonMessageSerializer`, the default `IMessageSerializer` for [Azure Service Bus](../Late4dTrain.Route66.AzureServiceBus/README.md) and [RabbitMQ](../Late4dTrain.Route66.RabbitMq/README.md). Both broker registration packages supply it. [Direct](../Late4dTrain.Route66.Direct/README.md) passes the message object to local handlers. [Sagas](../Late4dTrain.Route66.Sagas/README.md#state) store their state and buffered messages separately, using their own JSON calls.

## Round-trip a contract

In a .NET 10 console app with implicit usings, reference this project and put the following in `Program.cs`. No host, connection or router is needed.

```csharp
using System.Text;
using System.Text.Json.Serialization;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Serialization.SystemTextJson;

var serializer = new SystemTextJsonMessageSerializer();
var original = new ItemReserved("A13", 2);
var json = await serializer.SerializeAsync(original, CancellationToken.None);
Console.WriteLine(serializer.ContentType);
Console.WriteLine(json);

var bytes = Encoding.UTF8.GetBytes(json);
var copy = (ItemReserved)await serializer.DeserializeAsync(
    bytes, typeof(ItemReserved), CancellationToken.None);
Console.WriteLine(copy == original);

public record ItemReserved(
    [property: JsonPropertyName("sku")] string ProductCode,
    int Quantity) : IEvent;
```

Expected output

```text
application/json
{"sku":"A13","Quantity":2}
True
```

`SerializeAsync<T>` writes JSON to a stream, passing the token to the serializer, and returns a string. The broker envelope factory encodes the text as UTF-8. `DeserializeAsync` takes the UTF-8 bytes and the receiving route's .NET type. It currently parses synchronously, then returns a completed task. Its token cannot interrupt that parse.

## Compatibility and failures

| Symptom | Check |
|---|---|
| A property arrives with its default value | Mapping uses case-sensitive property names. Align the schema or specify `[JsonPropertyName]`. Extra properties are normally ignored. |
| A consumer expects enum strings | The default is numeric enum values. Keep values stable or specify a converter on the contract. |
| A field is missing | Public properties are included by default. Use properties or an explicit `[JsonInclude]` where appropriate. |
| A message is rejected before the handler runs | Verify the wire type, media type and JSON shape. Invalid JSON or a JSON `null` message raises `JsonException` for a reference-type contract. |
| A query returns no value | A null result travels as an empty answer payload. The broker query pipeline handles that separately from JSON message deserialization. |

The broker receiver accepts a missing content type and compares media types case-insensitively, ignoring parameters such as `charset=utf-8`. A mismatched media type or unreadable message results in rejection. See [CloudEvents](../../README.md#message-format-cloudevents) for the headers and [broker queries](../../README.md#queries-over-brokers) for answer envelopes.

## Change the serializer

ASP.NET Core JSON options do not flow into this class. For application-wide naming or converters, implement [`IMessageSerializer`](../Late4dTrain.Route66.Core/Abstractions/Serializer/IMessageSerializer.cs) and assign an instance to `serviceBus.Serializer` or `rabbitMq.Serializer` inside the corresponding registration callback.

- Return a matching `ContentType` and a textual payload. The envelope factory converts that string to UTF-8.
- Deserialize into the supplied route type. Support the message contracts, query results and failure payloads the endpoint exchanges.
- Coordinate sender and receiver settings and keep readers for older messages that may still be queued. Test a round trip using each deployed contract version.

[Core](../Late4dTrain.Route66.Core.Tests/README.md) covers envelope handling. The [Service Bus](../Late4dTrain.Route66.AzureServiceBus.Tests/README.md) and [RabbitMQ](../Late4dTrain.Route66.RabbitMq.Tests/README.md) tests exercise transport-specific properties.
