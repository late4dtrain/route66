# Route66 Azure Service Bus transport

Sends commands and queries to Azure Service Bus queues and publishes events to topics, as [CloudEvents](../../README.md#message-format-cloudevents), and receives them from queues and subscriptions. A query's answer comes back to the asking application's own session of its answer queue.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.AzureServiceBus` | `ServiceBusCommandTransport`, `ServiceBusEventTransport`, `ServiceBusQueryTransport`, `ServiceBusAnswerReceiver`, `ServiceBusReceiveLoop`, `ServiceBusEntityCreator` |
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

Then inject `ICommandRouter`/`IEventRouter` (or `IRoute66Router`) and call `SendAsync` or `PublishAsync`. The task completes once Service Bus has accepted the message.

## Options

### `UseAzureServiceBus(string connectionString, Action<Route66AzureServiceBusOptions> configure)`

Runs `configure` once and adds a route for every `Send`, `Publish` and `Query` in it. To use more than one namespace, call `UseAzureServiceBus` once per connection string. Each message type can still be routed only once across all transports.

Returns a `Route66AzureServiceBusBuilder`, whose `EnsureCreated()` creates the queues, topics and subscriptions the routes use; see [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions).

### `Route66AzureServiceBusOptions`

| Member | Default | What it does |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Connection string for the namespace. Setting it inside `configure` replaces the argument. |
| `Serializer` | `SystemTextJsonMessageSerializer` | Serializes the message into the body. Its `ContentType` becomes the message's content type. Applies to the routes in this `UseAzureServiceBus` call. |
| `Send<TCommand>().To(string queueName)` | | Sends `TCommand` to the queue, where one consumer receives it |
| `Publish<TEvent>().To(string topicName)` | | Publishes `TEvent` to the topic, where every subscription gets a copy |
| `Query<TQuery>().To(string queueName)` | | Sends the query `TQuery` to the queue of the application that answers it, and waits for the answer; see [Queries](#queries) |
| `AnswerQueue` | None | The session-enabled queue answers to this application's queries come back to. Required with `Query` routes. |
| `QueryTimeout` | 30 seconds | How long `QueryAsync` waits for an answer before throwing `QueryTimeoutException`; also the query's time to live |
| `Receive<TMessage>().From(string queueName)` | | Handles `TMessage`, a command, event or query, when it arrives on the queue; see [Receiving](#receiving) |
| `Receive<TMessage>().From(string topicName, string subscriptionName)` | | Handles `TMessage`, a command or event, when it arrives on the topic's subscription |
| `Receive<TMessage>().WithHandler<THandler>().From(…)` | | Registers the specified handler as transient for the received message; omit `WithHandler` to use existing DI registrations, including saga handlers |
| `MaxConcurrentMessages` | `1` | How many received messages each queue or subscription handles at once |
| `UseAzureServiceBus(…).EnsureCreated()` | Off | Creates the queues, topics and subscriptions this call's routes use at startup, if they don't exist; see [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions) |

**Connection string:** use a namespace-level connection string:

```
Endpoint=sb://<namespace>.servicebus.windows.net/;SharedAccessKeyName=<policy>;SharedAccessKey=<key>
```

Leave out `EntityPath`. Route66 creates a sender for each queue or topic, and the Service Bus client rejects any queue or topic name that doesn't match the connection string's `EntityPath`. The shared access policy needs the Send claim, the Listen claim to receive, and the Manage claim for `EnsureCreated()`.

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

## Configuration

`UseAzureServiceBus()`, without a connection string, reads the `AzureServiceBus` section of the configuration given to `AddRoute66`. `UseAzureServiceBus(section)` reads any section you give it, for a second namespace. See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for the rules.

```json
"AzureServiceBus": {
  "ConnectionString": "Endpoint=sb://…",
  "MaxConcurrentMessages": 4,
  "EnsureCreated": true,
  "AnswerQueue": "dinners-answers",
  "QueryTimeout": "00:00:10",
  "Send":    [ { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" } ],
  "Publish": [ { "MessageType": "com.late4dtrain.dinner_is_ready", "Topic": "dinner-events" } ],
  "Query":   [ { "MessageType": "com.late4dtrain.get_stock", "Queue": "stock-queries" } ],
  "Receive": [
    { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" },
    { "MessageType": "com.late4dtrain.dinner_is_ready", "Topic": "dinner-events", "Subscription": "kitchen" },
    { "MessageType": "com.late4dtrain.get_dinner", "Queue": "dinner-queries" }
  ]
}
```

| Setting | Same as |
|---|---|
| `ConnectionString` | The `connectionString` argument; required |
| `MaxConcurrentMessages` | `MaxConcurrentMessages` |
| `AnswerQueue` | `AnswerQueue` |
| `QueryTimeout` | `QueryTimeout`, a `TimeSpan` such as `00:00:10` |
| `EnsureCreated` | `.EnsureCreated()` when `true` |
| `Send` | `Send<T>().To(Queue)` |
| `Publish` | `Publish<T>().To(Topic)` |
| `Query` | `Query<T>().To(Queue)` |
| `Receive` | `Receive<T>().From(Queue)`, or `.From(Topic, Subscription)`; a query only from a `Queue` |

`MessageType` is the message's CloudEvents type name. `Serializer` can only be set in code, in the callback, which runs after the section is read.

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
| `ApplicationProperties["cloudEvents_traceparent"]` | The W3C trace context of the span that sent the message. Only present when something was traced. |
| `ApplicationProperties["cloudEvents_tracestate"]` | Its W3C trace state, when there is one |

Since `MessageId` is unique per send, [duplicate detection](https://learn.microsoft.com/azure/service-bus-messaging/duplicate-detection) on a queue or topic discards copies of the same send, but not separate sends of an equal message.

## Scheduling

`ScheduleSendAsync` and `SchedulePublishAsync` (see [Scheduling](../../README.md#scheduling)) use Service Bus [scheduled messages](https://learn.microsoft.com/azure/service-bus-messaging/message-sequencing#scheduled-messages). The message goes to Service Bus straight away with `ScheduleMessageAsync`, and Service Bus enqueues it, on the queue or on each of the topic's subscriptions, at the given time.

Scheduling uses the same routes as immediate dispatch. A scheduled command arrives at the same queue, and a scheduled event is copied to the same subscriptions:

```csharp
// These types already have Send<MakeDinner>().To("make-dinner") and
// Publish<DinnerIsReady>().To("dinner-is-ready") routes in this application.
await commandRouter.ScheduleSendAsync(new MakeDinner(dinnerId), TimeSpan.FromMinutes(5));
await eventRouter.SchedulePublishAsync(new DinnerIsReady(dinnerId), TimeSpan.FromMinutes(5));
```

- Service Bus stores scheduled messages, so they survive restarts of the application.
- The message is the same as an immediate one. Its CloudEvents `time` is when it was scheduled, not when it's delivered.
- A missing queue or topic fails when scheduling, as it does for an immediate send.
- **Size limit:** a message's body is capped by the tier — 256 KB on Standard, 100 MB on Premium — and a scheduled message can be at most 1 MB, because `ScheduleMessageAsync` can't schedule anything larger. This only matters on the Premium tier, where immediate messages can be bigger. Keep scheduled messages small: carry IDs, and keep large data in storage that the message points to.
- **ID:** the `ScheduledMessage.Id` is the message's Service Bus sequence number. It only means something on the queue or topic that scheduled it, which is where cancelling sends it.
- **Withdrawing:** `CancelScheduledSendAsync`/`CancelScheduledPublishAsync` cancel by sequence number and return `true`. They return `false` if Service Bus no longer has the message (already enqueued or already cancelled), or if the ID isn't a sequence number. Service Bus warns that a cancel arriving while the message is being enqueued may not stop it, so handlers should still check that their work is needed. See [Cancelling a scheduled message](../../README.md#cancelling-a-scheduled-message).

## Receiving

The API's `Send<MakeDinner>().To("make-dinner")` route is paired with the kitchen's receive route:

```csharp
// Route66.Demo.Kitchen, a separate application
options.UseAzureServiceBus(connectionString, serviceBus =>
{
    serviceBus.MaxConcurrentMessages = 4;
    serviceBus.Receive<MakeDinner>().WithHandler<MakeDinnerHandler>().From("make-dinner"); // queue
});
```

Group all message types received from one queue or topic subscription in the same `UseAzureServiceBus` call. Registering that receiver again in the same namespace throws during registration, even across `AddRoute66` calls. Otherwise competing processors could reject each other's messages.

The kitchen publishes `DinnerIsReady` to the `dinner-is-ready` topic. Give each independent subscriber its own subscription so each receives every event:

```csharp
// Route66.Demo.OrderBoard, separate project/service
options.UseAzureServiceBus(connectionString, serviceBus =>
    serviceBus.Receive<DinnerIsReady>().WithHandler<OrderBoardProjection>()
        .From("dinner-is-ready", "order-board"));

// Route66.Demo.Notifications, another project/service or deployment
options.UseAzureServiceBus(connectionString, serviceBus =>
    serviceBus.Receive<DinnerIsReady>().WithHandler<DinnerReadyNotifier>()
        .From("dinner-is-ready", "notifications"));
```

`WithHandler<THandler>()` registers that handler as transient for the selected message. Omit it for a handler already registered in DI or supplied by a saga mapping. More than one `WithHandler` is valid for an event. Handler services are shared by all transports in the application; the receive declaration does not filter execution by transport.

- **Processing:** each queue or subscription gets a `ServiceBusProcessor`, started and stopped by a hosted service, with `MaxConcurrentMessages` as its `MaxConcurrentCalls`. Messages are received in peek-lock mode and settled by Route66.
- **Concurrency and ordering:** above 1, a queue's handlers run concurrently and its messages are no longer handled in order. The setting applies to every queue and subscription in the same `UseAzureServiceBus` call, and to each instance of the application separately. Prefetch is left at the client's default.
- **Several instances** on one queue share it: each message goes to one of them. On a topic, each *subscription* gets a copy, so two instances sharing a subscription split its messages, while two instances with a subscription each both see every event.
- **Handled:** the message is completed.
- **Can never be handled:** the message is dead-lettered with the reason `Route66.Rejected` and the cause as its description. That covers a message that isn't a CloudEvent, has a type this queue doesn't receive, has a different content type, or has data that can't be read. If it carries a `ReplyTo`, a failure answer is sent there first, so a caller waiting on it fails at once instead of timing out.
- **Already handled:** with [`RememberHandledMessages`](../../README.md#messages-delivered-more-than-once), a message this application has already handled is completed without running its handlers again.
- **A command's or event's handler throws:** the message is abandoned and delivered again, immediately and with no back-off, so a message that always fails spins at full rate until the queue's or subscription's `MaxDeliveryCount` is reached and Service Bus dead-letters it itself.
- **A query's handler throws:** the failure goes back to the caller and the message is completed. It isn't delivered again: it has been answered.
- **A handler throws `DeadLetterMessageException`:** Route66 dead-letters the message immediately with reason `Route66.Rejected` and the exception message as its description. A query also gets a failed answer before the message is dead-lettered.
- **Anything else in the receive path throws** — including a failure to send a query's answer — and the message is abandoned, so a query whose answer couldn't be published is handled again on redelivery.
- **The lock can lapse:** a handler that runs longer than the message's lock loses it, and completing then fails with `MessageLockLost`; the message is delivered again. Settling can fail for other reasons too, in which case the error is logged (event 3014) and the broker redelivers once the lock expires.
- **Already handled** applies to commands and events only. A query is never skipped, even with `RememberHandledMessages` on, because the caller is waiting for an answer.
- **Handlers:** a received command or query needs exactly one handler, checked during `AddRoute66`. A received event goes to all of its handlers, each with the CloudEvent's IDs on its context. See [Receiving from brokers](../../README.md#receiving-from-brokers).
- **Queries:** answered to the query's `ReplyTo` queue, in the session its `ReplyToSessionId` names, then completed. A failing handler's error is sent back instead, and the query is completed: it has been answered. See [Queries](#queries).
- **Hosting:** run the application on the .NET Generic Host or ASP.NET Core, whose hosted services start the processors. Without a host, resolve the `ServiceBusReceiveLoop` singletons and call `StartAsync`/`StopAsync` yourself, as the tests do.

## Queries

```csharp
// The front of house asks:
options.UseAzureServiceBus(connectionString, serviceBus =>
{
    serviceBus.AnswerQueue = "front-of-house-answers";
    serviceBus.QueryTimeout = TimeSpan.FromSeconds(10);
    serviceBus.Query<GetDishes>().To("kitchen-queries");
});

// The kitchen answers, with an ordinary IQueryHandler<GetDishes, IReadOnlyList<Dish>>:
options.UseAzureServiceBus(connectionString, serviceBus => serviceBus.Receive<GetDishes>().From("kitchen-queries"));
```

- **The answer queue:** answers come back to `AnswerQueue`, a queue with sessions. Each instance of the asking application receives a session of its own, under a new ID each time it starts, so instances share the queue and each gets its own answers. A query names the queue and the session as its `ReplyTo` and `ReplyToSessionId`, and the answering application sends the answer there.
- **Receiving answers:** a `ServiceBusSessionProcessor` limited to the instance's session, in `ReceiveAndDelete` mode, started on the first query and closed with the service provider.
- **Lifetimes:** the query's time to live is `QueryTimeout`, so it isn't answered after nobody is waiting, and the answer gets the query's time to live too.
- **Failures and timeouts:** `QueryAsync` throws `QueryFailedException` when the answering handler threw, and `QueryTimeoutException` when no answer came within `QueryTimeout`. See [Queries over brokers](../../README.md#queries-over-brokers).
- **What an answer looks like** on the answer queue, for anyone debugging one: an ordinary CloudEvent whose `cloudEvents_type` is the query's type plus `.answered` or `.failed`, whose `cloudEvents_causationid` is the query's ID, and whose `SessionId` is the asking instance's. A failed answer's body is a `QueryFailure`: `ErrorType` and `Message`.
- **Not retried:** a query is sent once, and an answer is sent once. An answer that arrives for a query that has stopped waiting is dropped. `EnsureCreated()` runs once at startup, and the answer receiver is started once per query — if its session is lost while the application runs, it isn't re-armed.
- **Queues only:** a query is received from a queue, never from a topic subscription, where every subscription would answer.
- **Several namespaces:** the answer receiver is shared per connection string and queue name, so two `UseAzureServiceBus` calls against the same namespace can name the same `AnswerQueue` and share one session. A second *namespace* needs its own answer queue on it.
- **Both sides share a namespace:** the answer is sent to the query's `ReplyTo` on the answering application's own namespace. An asker on one namespace querying an answerer on another never gets its answer; it times out.
- **Several instances** share the answer queue, each receiving its own session under an ID generated when it first queries. After a restart an instance takes a new session, so answers to queries it sent before are delivered into a session nobody is listening on and sit until they expire — which is at most `QueryTimeout`, since the answer inherits the query's time to live. In-flight queries are lost at a restart either way: the caller is gone.
- **Shutdown:** the receive loops stop with the host and wait for the messages in hand, but the answer receiver is closed only when the container is disposed, so a `QueryAsync` in flight during shutdown ends in a timeout rather than a clean cancellation.

## Creating queues, topics and subscriptions

```csharp
options.UseAzureServiceBus(connectionString, serviceBus =>
{
    serviceBus.Send<MakeDinner>().To("make-dinner");
    serviceBus.Receive<MakeDinner>().From("make-dinner");
    serviceBus.Publish<DinnerIsReady>().To("dinner-events");
    serviceBus.Receive<DinnerIsReady>().From("dinner-events", "kitchen");
    serviceBus.Receive<DinnerCancelled>().From("dinner-events", "kitchen");
}).EnsureCreated();
```

`EnsureCreated()` creates whatever this call's routes use that doesn't exist yet, when the application starts. It's there so that a developer environment works without setting anything up first. It doesn't replace infrastructure code: create production namespaces with Terraform or Bicep, so that the application's connection string doesn't need the Manage claim.

| Route | Creates |
|---|---|
| `Send<T>().To(queue)`, `Query<T>().To(queue)`, `Receive<T>().From(queue)` | The queue |
| `AnswerQueue` | The queue, with sessions. An existing answer queue without sessions fails at startup, saying so. |
| `Publish<T>().To(topic)` | The topic |
| `Receive<T>().From(topic, subscription)` | The topic, and the subscription with a rule for each type received from it |

- **When:** a hosted service creates them as the host starts, before any other hosted service, so before anything is received. If it fails, the host doesn't start. Without the Generic Host, call `await serviceProvider.EnsureServiceBusEntitiesCreatedAsync()`.
- **Permissions:** the connection string needs the Manage claim.
- **Settings:** new queues, topics and subscriptions get Service Bus's defaults, such as a `MaxDeliveryCount` of 10. Topics need the Standard tier or above.
- **Subscription rules:** a new subscription only receives the types its routes receive. It doesn't get the default rule, which selects every message. Instead it gets one correlation filter rule per type, matching the `cloudEvents_type` application property. Other events published to the topic are never copied to it, so they aren't dead-lettered as types it doesn't receive. Each rule is named after the type name where that's a valid rule name: at most 50 letters, digits, `.`, `-` and `_`, beginning and ending with a letter or digit. Otherwise it keeps as much of the end of the name as fits, followed by `-` and eight hex characters of its hash; if nothing of the name survives, the rule is named `route66-<hash>`.
- **What exists is left alone:** queues, topics and subscriptions that exist keep their settings and rules. One exception: a subscription whose rules are all type rules like these, as when `EnsureCreated()` created it, gets a rule for each type that's newly received from it. A subscription with the default rule, or with any rule of your own, is never changed.
- **Removing a route** removes nothing. A type rule that's no longer needed stays, and messages of that type are dead-lettered as `Route66.Rejected`.
- **Several instances** can start at once: an entity that another instance creates in the meantime counts as created.
- **Your own code:** `ServiceBusEntityCreator` does the work, and you can use it directly with your own `ServiceBusAdministrationClient`.

## Logging

| Level | What's logged |
|---|---|
| Debug | Each send, publish, schedule and query, with the message ID and the queue or topic; each answer sent; each cancellation, and each one that found nothing to cancel |
| Information | Receiving starting and stopping on each queue or subscription, receiving answers starting, and everything `EnsureCreated()` creates |
| Warning | Each dead-lettered message, with the reason; a query answered with no `ReplyTo`; a message on the answer queue that isn't a CloudEvent |
| Error | A handler failing on a received message (a command or event is abandoned, to be delivered again; a query's failure is sent back), and errors the Service Bus processors report |

Message contents are never logged. A received message's handlers run inside a logging scope with its CloudEvent `id`, `correlationid` and `causationid`. See [Logging](../../README.md#logging) for the categories and the event IDs (3000–3999 for this package).

## Tracing and metrics

Sends and schedules are `send {queue or topic}` and `schedule {queue or topic}` producer spans, as are queries and the answers sent back, and each received message is a `process {queue or topic}` consumer span. The process span continues the sender's trace through `cloudEvents_traceparent`. Subscriptions are named in `messaging.destination.subscription.name`, and process spans carry the delivery count and enqueued time. The metrics are the OpenTelemetry messaging ones, with `messaging.system` set to `servicebus`, and `route66.query.duration` for each query's round trip. See [Tracing and metrics](../../README.md#tracing-and-metrics).

The Service Bus client library has tracing of its own. When it's on, its spans and Route66's appear together, with Route66's process span as the child of the library's span and linked to the sender's span.

## Connections and lifetime

- **Clients:** one `ServiceBusClient` per connection string, shared by all routes that use it. A sending application creates it when the router is first resolved, so a malformed connection string fails then; an application that only receives creates it when the host starts the receive loops, and fails there instead. Either way it connects on first use.
- **Senders:** one `ServiceBusSender` per route. Its identifier is the message type's class name, which shows up in Service Bus SDK logs. Answers go out through one sender per answer queue, identified as `answers`.
- **Answer receivers:** one per answer queue, started on the first query.
- **Disposal:** the DI container owns clients and senders, and closes them when the service provider is disposed, synchronously or asynchronously.
- **Retries:** a failed send is retried with the client's default retry policy, then thrown as a `ServiceBusException`.
- **Tracing:** the SDK adds W3C trace context (`Diagnostic-Id`, `traceparent`) to messages when tracing is enabled.

## Not supported yet

- Sessions, apart from the answer queue's, and receiving messages that were deferred
- Changing or deleting existing queues, topics, subscriptions or rules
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
| A received command or query has no handler | During `AddRoute66` | `InvalidOperationException`: `No command handler registered for command type <FullName>` (or `query`) |
| It has more than one | During `AddRoute66` | `InvalidOperationException`: `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` (or `query`) |
| Receiving a query from a topic subscription, in code | During `AddRoute66` | `InvalidOperationException`: `<FullName> is a query, which is received from a queue, not from a topic subscription.` |
| The same, from configuration | During `AddRoute66` | `InvalidOperationException`: `<path> receives <FullName>, a query, which comes from a queue: give it a Queue, and no Topic.` |
| `QueryTimeout` isn't positive, with query routes | During `AddRoute66` | `InvalidOperationException`: `QueryTimeout is <value>; it must be positive.` |
| `Query<T>()` for a type that isn't an `IQuery<TResult>` | During `AddRoute66` | `InvalidOperationException`: `Query<T>() has to be a query, an IQuery<TResult>; <FullName> isn't.` |
| Receiving a type that's no command, event or query | During `AddRoute66` | `InvalidOperationException`: `Only commands, events and queries can be received; <FullName> is none of them.` |
| A query route without an `AnswerQueue` | During `AddRoute66` | `InvalidOperationException`: `<FullName> is sent as a query over Service Bus, which needs an AnswerQueue: …` |
| No answer within `QueryTimeout` | From `QueryAsync` | `QueryTimeoutException`, a `TimeoutException` |
| The answering handler threw, or couldn't read the query | From `QueryAsync` | `QueryFailedException`, with `ErrorType`, `ErrorMessage` and `AnsweredBy` |
| `EnsureCreated()` finds the answer queue without sessions | At startup | `InvalidOperationException`: `Queue <name> is the answer queue, but it doesn't have sessions, which answers need. …` |
| `EnsureCreated()` with a connection string that lacks the Manage claim | At startup | `UnauthorizedAccessException` from the Service Bus administration client |

## Testing against a namespace

The tests in `Late4dTrain.Route66.AzureServiceBus.Tests` use fakes, apart from the namespace tests, which are skipped unless `ROUTE66_SERVICEBUS_CONNECTION_STRING` holds a connection string for a Standard namespace with the Manage claim. Each test creates its own queues and topic, named `route66-tests-<guid>`, and deletes them afterwards. The query tests also create a session-enabled answer queue.

[deploy/azure/terraform](../../deploy/azure/terraform/README.md) creates a suitable namespace, and the Integration tests workflow runs these tests against one.
