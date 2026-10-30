# Route66 Azure Service Bus transport

Sends commands to Azure Service Bus queues and publishes events to topics, as [CloudEvents](../../README.md#message-format-cloudevents), and receives them from queues and subscriptions. Queries are handled [in-process](../Late4dTrain.Route66.InProcess/README.md) only.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.AzureServiceBus` | `ServiceBusCommandTransport`, `ServiceBusEventTransport` |
| `Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection` | `UseAzureServiceBus`, `Route66AzureServiceBusOptions` and the route builders |

Built on `Azure.Messaging.ServiceBus` 7.18.2.

## Quick start

```csharp
services.AddRoute66(options =>
{
    options.Source = new Uri("https://late4dtrain.com/dinners");
    options.MessageTypePrefix = "com.late4dtrain";

    options.UseAzureServiceBus(configuration.GetConnectionString("ServiceBus")!, serviceBus =>
    {
        serviceBus.Send<MakeDinner>().To("make-dinner");
        serviceBus.Publish<DinnerIsReady>().To("dinner-is-ready");
    });
});
```

Then inject `ICommandRouter`/`IEventRouter` (or `IRouter`) and call `SendAsync` or `PublishAsync`. The task completes once Service Bus has accepted the message.

## Options

### `UseAzureServiceBus(string connectionString, Action<Route66AzureServiceBusOptions> configure)`

Runs `configure` once and adds a route for every `Send` and `Publish` in it. To use more than one namespace, call `UseAzureServiceBus` once per connection string. Each message type can still be routed only once across all transports.

### `Route66AzureServiceBusOptions`

| Member | Default | What it does |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Connection string for the namespace. Setting it inside `configure` replaces the argument. |
| `Serializer` | `SystemTextJsonMessageSerializer` | Serializes the message into the body. Its `ContentType` becomes the message's content type. Applies to the routes in this `UseAzureServiceBus` call. |
| `Send<TCommand>().To(string queueName)` | | Sends `TCommand` to the queue, where one consumer receives it |
| `Publish<TEvent>().To(string topicName)` | | Publishes `TEvent` to the topic, where every subscription gets a copy |
| `Receive<TMessage>().From(string queueName)` | | Handles `TMessage` when it arrives on the queue; see [Receiving](#receiving) |
| `Receive<TMessage>().From(string topicName, string subscriptionName)` | | Handles `TMessage` when it arrives on the topic's subscription |
| `MaxConcurrentMessages` | `1` | How many received messages each queue or subscription handles at once |

**Connection string:** use a namespace-level connection string:

```
Endpoint=sb://<namespace>.servicebus.windows.net/;SharedAccessKeyName=<policy>;SharedAccessKey=<key>
```

Leave out `EntityPath`. Route66 creates a sender for each queue or topic, and the Service Bus client rejects any queue or topic name that doesn't match the connection string's `EntityPath`. The shared access policy needs the Send claim, and the Listen claim to receive.

**Serializer:** the default uses System.Text.Json with its default settings, so properties keep their .NET names (`DinnerId`, not `dinnerId`). To change that, or to use another format, assign any `IMessageSerializer`:

```csharp
serviceBus.Serializer = new MyProtobufSerializer();   // ContentType => "application/x-protobuf"
```

### Settings shared with the other transports

These are set on `AddRoute66`, not here, and apply to every broker transport. Both describe the CloudEvents sent:

| `Route66Builder` member | Default | What it does |
|---|---|---|
| `Source` | The entry assembly's name | The CloudEvents `source`: which application sent the message. See [Setting the source](../../README.md#setting-the-source). |
| `MessageTypePrefix` | None | Names message types without `[MessageType]` as `<prefix>.<class_name>`. See [Naming message types](../../README.md#naming-message-types). |

## What a message looks like

Messages follow the CloudEvents [AMQP binding](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/amqp-protocol-binding.md) in binary content mode:

| `ServiceBusMessage` | Value |
|---|---|
| `Body` | The serialized message |
| `ContentType` | The serializer's `ContentType`, e.g. `application/json` |
| `MessageId` | A new GUID for every send; the same value as `cloudEvents_id` |
| `CorrelationId` | The conversation's correlation ID; see [Correlation and causation](../../README.md#correlation-and-causation) |
| `ApplicationProperties["cloudEvents_specversion"]` | `1.0` |
| `ApplicationProperties["cloudEvents_id"]` | The message ID |
| `ApplicationProperties["cloudEvents_source"]` | `Source` |
| `ApplicationProperties["cloudEvents_type"]` | The message type name |
| `ApplicationProperties["cloudEvents_time"]` | When it was sent, as a UTC `DateTime` (an AMQP timestamp) |
| `ApplicationProperties["cloudEvents_correlationid"]` | The conversation's correlation ID; see [Correlation and causation](../../README.md#correlation-and-causation) |
| `ApplicationProperties["cloudEvents_causationid"]` | The ID of the message being handled when this one was sent. Only present when sent from a handler. |

Since `MessageId` is unique per send, [duplicate detection](https://learn.microsoft.com/azure/service-bus-messaging/duplicate-detection) on a queue or topic discards copies of the same send, but not separate sends of an equal message.

## Scheduling

`ScheduleSendAsync` and `SchedulePublishAsync` (see [Scheduling](../../README.md#scheduling)) use Service Bus [scheduled messages](https://learn.microsoft.com/azure/service-bus-messaging/message-sequencing#scheduled-messages). The message goes to Service Bus straight away with `ScheduleMessageAsync`, and Service Bus enqueues it, on the queue or on each of the topic's subscriptions, at the given time.

- Service Bus stores scheduled messages, so they survive restarts of the application.
- The message is the same as an immediate one. Its CloudEvents `time` is when it was scheduled, not when it's delivered.
- A missing queue or topic fails when scheduling, as it does for an immediate send.
- **Size limit:** a scheduled message can be at most 1 MB, because `ScheduleMessageAsync` can't schedule anything larger. This only matters on the Premium tier, where immediate messages can be bigger. Keep scheduled messages small: carry IDs, and keep large data in storage that the message points to.
- **ID:** the `ScheduledMessage.Id` is the message's Service Bus sequence number. It only means something on the queue or topic that scheduled it, which is where cancelling sends it.
- **Withdrawing:** `CancelScheduledSendAsync`/`CancelScheduledPublishAsync` cancel by sequence number and return `true`. They return `false` if Service Bus no longer has the message (already enqueued or already cancelled), or if the ID isn't a sequence number. Service Bus warns that a cancel arriving while the message is being enqueued may not stop it, so handlers should still check that their work is needed. See [Cancelling a scheduled message](../../README.md#cancelling-a-scheduled-message).

## Receiving

```csharp
options.UseAzureServiceBus(connectionString, serviceBus =>
{
    serviceBus.MaxConcurrentMessages = 4;
    serviceBus.Receive<MakeDinner>().From("make-dinner");                  // queue
    serviceBus.Receive<DinnerIsReady>().From("dinner-is-ready", "kitchen"); // topic subscription
});
```

- **Processing:** each queue or subscription gets a `ServiceBusProcessor`, started and stopped by a hosted service, with `MaxConcurrentMessages` as its `MaxConcurrentCalls`. Messages are received in peek-lock mode and settled by Route66.
- **Handled:** the message is completed.
- **Can never be handled:** the message is dead-lettered with the reason `Route66.Rejected` and the cause as its description. That covers a message that isn't a CloudEvent, has a type this queue doesn't receive, has a different content type, or has data that can't be read.
- **A handler throws:** the message is abandoned and delivered again. After the queue's or subscription's `MaxDeliveryCount`, Service Bus dead-letters it itself.
- **Handlers:** a received command needs exactly one handler, checked during `AddRoute66`. A received event goes to all of its handlers, each with the CloudEvent's IDs on its context. See [Receiving from brokers](../../README.md#receiving-from-brokers).
- **Hosting:** run the application on the .NET Generic Host or ASP.NET Core, whose hosted services start the processors.

## Connections and lifetime

- **Clients:** one `ServiceBusClient` per connection string, shared by all routes that use it. It's created when the router is first resolved, so a malformed connection string fails then, and it connects on the first send.
- **Senders:** one `ServiceBusSender` per route. Its identifier is the message type's class name, which shows up in Service Bus SDK logs.
- **Disposal:** the DI container owns clients and senders, and closes them when the service provider is disposed, synchronously or asynchronously.
- **Retries:** a failed send is retried with the client's default retry policy, then thrown as a `ServiceBusException`.
- **Tracing:** the SDK adds W3C trace context (`Diagnostic-Id`, `traceparent`) to messages when tracing is enabled.

## Not supported yet

- Queries
- Sessions, and receiving messages that were deferred
- Creating queues, topics or subscriptions; create them as part of your infrastructure
- Microsoft Entra ID (`TokenCredential`, managed identity) and custom `ServiceBusClientOptions`, such as AMQP over WebSockets or a different retry policy
- Per-message settings: `SessionId`, `PartitionKey`, `TimeToLive`, `Subject`
- Scheduling messages over 1 MB
- Sending in batches

## Errors

| Situation | Thrown | Exception |
|---|---|---|
| Sending or publishing a type with no route | At dispatch | `InvalidOperationException`: `No route found for command type <FullName>` |
| The same message type routed twice, by any transports | During `AddRoute66` | `InvalidOperationException`: `Multiple routes registered for … Exactly one route is required.` |
| Two brokered message types with the same type name | When the router is first resolved | `InvalidOperationException`: `Message types <A> and <B> are both named "<name>". Give one of them its own name with [MessageType].` |
| The queue or topic doesn't exist | At send | `ServiceBusException` with `Reason` `MessagingEntityNotFound` |
| Scheduling with a negative delay | When scheduling | `ArgumentOutOfRangeException`: `A delay can't be negative.` |
| The queue or topic name doesn't match `EntityPath` in the connection string | When the router is first resolved | `ArgumentException` from the Service Bus client |
| The connection string can't be parsed | When the router is first resolved | `FormatException` from the Service Bus client |
| A received command has no handler, or more than one | During `AddRoute66` | `InvalidOperationException`: `No command handler registered for command type <FullName>` |
| Receiving a query | During `AddRoute66` | `InvalidOperationException`: `Only commands and events can be received; <FullName> is neither.` |
