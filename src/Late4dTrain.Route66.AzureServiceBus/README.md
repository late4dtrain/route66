# Route66 Azure Service Bus transport

Sends commands and queries to Azure Service Bus queues and publishes events to topics, as [CloudEvents](../../README.md#message-format-cloudevents), and receives them from queues and subscriptions. A query's answer comes back to the asking application's own session of its answer queue.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.AzureServiceBus` | `ServiceBusCommandTransport`, `ServiceBusEventTransport`, `ServiceBusQueryTransport`, `ServiceBusAnswerReceiver`, `ServiceBusReceiveLoop`, `ServiceBusEntityCreator` |
| [`Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection`](../Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md) | `UseAzureServiceBus`, route builders and a complete worker example |

Built on `Azure.Messaging.ServiceBus` 7.18.2.

## Quick start

```csharp
using System;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;

var serviceBusConnection = configuration.GetConnectionString("ServiceBus")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:ServiceBus.");

services.AddRoute66(options =>
{
    options.Source = new Uri("https://late4dtrain.com/dinners");
    options.MessageTypePrefix = "com.late4dtrain";

    options.UseAzureServiceBus(serviceBusConnection, serviceBus =>
    {
        serviceBus.Send<MakeDinner>().To("make-dinner");
        serviceBus.Publish<DinnerIsReady>().To("dinner-is-ready");
    });
});
```

Supply `ConnectionStrings__ServiceBus` through your environment or configure `ConnectionStrings:ServiceBus` in a secret store. Provision the queue and topic first, or use [development provisioning](#creating-queues-topics-and-subscriptions). Inject `ICommandRouter` or `IEventRouter` (or `IRoute66Router` for both). `SendAsync` and `PublishAsync` complete when Service Bus accepts the message. A subscriber needs a matching subscription in place when the event is published.

## Options

### `UseAzureServiceBus(string connectionString, Action<Route66AzureServiceBusOptions> configure)`

Call `UseAzureServiceBus` separately for each namespace. `Send`, `Publish` and `Query` declare outgoing routes. Only one outgoing route is allowed for a given message type and kind across all transports. `Receive` adds an independent [incoming route](#receiving).

Returns a `Route66AzureServiceBusBuilder`, whose `EnsureCreated()` creates the queues, topics and subscriptions the routes use; see [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions).

### Namespace and credential

Pass the fully qualified namespace and either a `TokenCredential` or a credential factory to `UseAzureServiceBus`. See [managed identity and client settings](../Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md#managed-identity-and-client-settings) for setup, credential ownership and separate provisioning.

### `Route66AzureServiceBusOptions`

| Member | Default | What it does |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | Connection string for the namespace. Setting it inside `configure` replaces the argument. |
| `Serializer` | `SystemTextJsonMessageSerializer` | Serializes the message into the body. Its `ContentType` becomes the message's content type. Applies to the routes in this `UseAzureServiceBus` call. |
| `Send<TCommand>().To(string queueName)` | | Sends `TCommand` to the queue, where one consumer receives it |
| `Publish<TEvent>().To(string topicName)` | | Publishes `TEvent` to the topic, where each matching subscription gets a copy |
| `Query<TQuery>().To(string queueName)` | | Sends the query `TQuery` to the queue of the application that answers it, and waits for the answer; see [Queries](#queries) |
| `AnswerQueue` | None | The session-enabled queue answers to this application's queries come back to. Required with `Query` routes. |
| `QueryTimeout` | 30 seconds | Reply wait after sending, and upper bound on the request TTL |
| `QueryLimits` | None | Optional [total timeout and outstanding query limits](#query-limits) |
| `StrictReplies` | None | [Explicit allowlist or deny-all reply policy](#restrict-query-replies) |
| `Receive<TMessage>().From(string queueName)` | | Handles `TMessage`, a command, event or query, when it arrives on the queue; see [Receiving](#receiving) |
| `Receive<TMessage>().From(string topicName, string subscriptionName)` | | Handles `TMessage`, a command or event, when it arrives on the topic's subscription |
| `Receive<TMessage>().WithHandler<THandler>().From(…)` | | Registers the specified handler as transient for the received message; omit `WithHandler` to use existing DI registrations, including saga handlers |
| `MaxConcurrentMessages` | `1` | How many received messages each queue or subscription handles at once |
| `PrefetchCount` | `0` | Maximum locked deliveries buffered per business receiver, from 0 to 65,535. Zero disables prefetch. |
| `Capacity` | Off | [Bound outgoing requests](#capacity-and-prefetch) per destination with `BrokerCapacityOptions` |
| `UseAzureServiceBus(…).EnsureCreated()` | Off | Creates the queues, topics and subscriptions this call's routes use at startup, if they don't exist; see [Creating queues, topics and subscriptions](#creating-queues-topics-and-subscriptions) |

Use a namespace-level connection string without `EntityPath`. Route66 creates senders and processors for different entities on the same client. Grant Send for outgoing messages, Listen for receiving and Manage for `EnsureCreated()`. Both sides of a query send and receive.

The default serializer uses System.Text.Json with its default settings, which preserve property names such as `DinnerId`. A custom `IMessageSerializer` returns a string that Route66 encodes as UTF-8. Configure compatible serializers on both sides.

```csharp
serviceBus.Serializer = new MyXmlSerializer();   // ContentType => "application/xml"
```

### Settings shared with the other transports

Set both options on `AddRoute66` to control the CloudEvents metadata shared by the broker transports.

| `Route66Builder` member | Default | What it does |
|---|---|---|
| `Source` | The entry assembly's name | The CloudEvents `source`: which application sent the message. See [Setting the source](../../README.md#setting-the-source). |
| `MessageTypePrefix` | None | Names message types without `[MessageType]` as `<prefix>.<class_name>`. See [Naming message types](../../README.md#naming-message-types). |

## Configuration

`UseAzureServiceBus()`, without a connection string, reads the `AzureServiceBus` section of the configuration given to `AddRoute66`. `UseAzureServiceBus(section)` reads any section you give it, for a second namespace. See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for the rules.

```json
{
  "Route66": {
    "MessageTypePrefix": "com.late4dtrain",
    "AzureServiceBus": {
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
  }
}
```

Set `Route66__AzureServiceBus__ConnectionString` through a private configuration provider or the environment. Register handlers for received commands and queries in code before this call. To find outgoing types in a shared contracts assembly, include it with `AddMessageTypesFrom`.

```csharp
services.AddRoute66(configuration.GetSection("Route66"), routes =>
{
    routes.AddMessageTypesFrom(typeof(MakeDinner).Assembly);
    routes.UseAzureServiceBus();
});
```

| Setting | Same as |
|---|---|
| `ConnectionString` | The `connectionString` argument; required |
| `MaxConcurrentMessages` | `MaxConcurrentMessages` |
| `PrefetchCount` | `PrefetchCount` |
| `Capacity` | Object with the property names of `BrokerCapacityOptions` |
| `AnswerQueue` | `AnswerQueue` |
| `QueryTimeout` | `QueryTimeout`, a `TimeSpan` such as `00:00:10` |
| `QueryLimits` | Nested `TotalTimeout`, `MaxPending` and `ShutdownTimeout`. Durations use `TimeSpan` syntax. |
| `StrictReplies` | `Queues` or `DenyAll`. See [reply permissions](#restrict-query-replies). |
| `EnsureCreated` | `.EnsureCreated()` when `true` |
| `Send` | `Send<T>().To(Queue)` |
| `Publish` | `Publish<T>().To(Topic)` with optional `UseSessions` for [event sessions](#event-sessions) |
| `Query` | `Query<T>().To(Queue)` |
| `Receive` | Specify either `Queue` alone or both `Topic` and `Subscription`. A query requires `Queue` alone. Registration rejects blank names and mixed sources. For events set `Endpoint` to [isolate a subscriber](#named-event-subscribers) and `UseSessions` to `true` to receive by stream. Set `RequireHandler` to `true` to check for a subscriber at startup. Use [`RecoveryEndpoint` and optional `ImportDeadLetters`](#durable-retry-and-dead-letter-import) for durable retry. |

`MessageType` is the CloudEvents type name. The callback can override scalar settings and set `Serializer`. Route66 adds configured routes after the callback, so a duplicate outgoing route in code and configuration fails registration.

## Capacity and prefetch

Set `Capacity` inside [the registration callback](../Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/README.md#capacity-settings) to limit each queue or topic independently. A destination shares one limit across message types in that registration, including scheduled sends and queries. Each registration, provider and replica adds its own budget even when two registrations reuse an SDK client. Queries acquire a permit before starting the answer receiver and release it before waiting for a reply. Answer senders, settlement and schedule cancellation use separate paths.

Admission runs before serialization. `MaxInFlight` bounds simultaneous operations, `QueueLimit` caps waiting callers and `AdmissionTimeout` bounds each wait. Configure `RatePerSecond` and `Burst` together for a token bucket. A batch needs one operation slot and one token per item. A full queue, timeout, open circuit or batch larger than the burst raises `BrokerOverloadedException`. Inspect its `Reason` and use a bounded retry policy or durable handoff. Admission rejections count towards `route66.admission.rejected` and leave `messaging.client.sent.messages` unchanged. Include admission and SDK retries in the caller's deadline.

The circuit counts transient connection, timeout and throttling failures after SDK retries. Caller cancellation, serialization errors and missing entities leave it unchanged. `FailureThreshold` failures within `FailureWindow` open the circuit for `BreakDuration` plus bounded jitter. One probe can then succeed and restore capacity gradually. Watch admission delay, throttling, in-flight operations and settlement failures when tuning.

Prefetch and handler concurrency have independent budgets. For an ordinary queue with four workers and eight prefetched records, allow memory for at least twelve deliveries plus decoding, object and SDK overhead. For sessions, budget a buffer per active session, with one callback at a time per session. Locks age in the buffer. Leave room in the lock duration for queueing behind slow handlers, retries and settlement. Lower prefetch first if lock loss increases. Query answer sessions retain their own settings.

When `BrokerOverloadedException` reaches the receiver, it closes intake before abandoning the affected message, drains the processor and waits five seconds or the remaining circuit cooldown, whichever is longer, before attempting to restart. A manual pause, stop or disposal supersedes that restart even during SDK startup. A manual `PauseAsync` waits for any current drain. Cancelling that wait leaves intake paused until an explicit restart. Sustained pressure can still exhaust the broker delivery count. Use [durable retry](#durable-retry-and-dead-letter-import) for longer outages. To revert tuning, drain and restart with `Capacity` omitted and `PrefetchCount` set to zero.

## Explicit batches

Inject `IBatchRouter` from `Late4dTrain.Route66.Batching` for immediate top-level commands or events. Supply one message contract and route per call. Keep the original items for reconciliation.

```csharp
var items = dinnerIds.Select(id => new BatchItem<MakeDinner>(new MakeDinner(id))).ToArray();
var outcomes = await batches.SendBatchAsync(items, new BatchLimits(maxItems: 50, maxBytes: 256 * 1024),
    cancellationToken);
var unresolved = outcomes.Where(item => item.Status != BatchStatus.Confirmed).ToArray();
```

Use `PublishBatchAsync` for events. One CloudEvent and trace context travel with each item. Route66 preflights every SDK batch before sending, charging encoded bytes including batch overhead against the whole call. A record that cannot fit an empty SDK batch rejects the entire request before publication. Contiguous records split at SDK size, session and partition boundaries. The default limits are 100 items and 1 MiB total. Allow for up to `MaxInFlight × MaxBytes` of encoded batches per destination plus original objects, serializer buffers and SDK overhead.

Publication can make partial progress. Each indexed outcome retains its original metadata. An acknowledged group is `Confirmed`, a definite rejection is `Failed`, uncertain progress is `Unknown` and later groups remain `Unattempted`. Cancellation before sending propagates normally. After sending starts, inspect `BatchCanceledException.Outcomes`. Reconcile uncertain items using their original IDs and idempotent consumers. Each delivery still has its own handler scope and settlement. Use the ordinary transactional APIs inside handlers, outbox capture and sagas.

## What a message looks like

Messages follow the CloudEvents [AMQP binding](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/amqp-protocol-binding.md) in binary content mode:

| `ServiceBusMessage` | Value |
|---|---|
| `Body` | The serialized message |
| `ContentType` | The serializer's `ContentType`, e.g. `application/json` |
| `MessageId` | The same value as `cloudEvents_id`. Ordinary sends create a GUID. A saga resending a stored message keeps its original ID. |
| `CorrelationId` | The conversation's correlation ID; see [Correlation and causation](../../README.md#correlation-and-causation) |
| `ApplicationProperties["cloudEvents_specversion"]` | `1.0` |
| `ApplicationProperties["cloudEvents_id"]` | The message ID |
| `ApplicationProperties["cloudEvents_source"]` | `Source` |
| `ApplicationProperties["cloudEvents_type"]` | The message type name |
| `ApplicationProperties["cloudEvents_time"]` | Supplied occurrence time as a UTC AMQP timestamp, omitted if unknown |
| `cloudEvents_subject`, `cloudEvents_dataschema` | Optional event subject and schema identifier |
| `cloudEvents_streamkey`, `cloudEvents_sequence` | Optional stream identity and positive sequence as strings |
| `cloudEvents_<extension>` | Bounded text metadata exposed to handlers only when approved on their contract |
| `ApplicationProperties["cloudEvents_correlationid"]` | The conversation's correlation ID; see [Correlation and causation](../../README.md#correlation-and-causation) |
| `ApplicationProperties["cloudEvents_causationid"]` | The ID of the message being handled when this one was sent. Only present when sent from a handler. |
| `ApplicationProperties["cloudEvents_traceparent"]` | The W3C trace context of the span that sent the message. Only present when something was traced. |
| `ApplicationProperties["cloudEvents_tracestate"]` | Its W3C trace state, when there is one |

When enabled, Service Bus [duplicate detection](https://learn.microsoft.com/azure/service-bus-messaging/duplicate-detection) uses the message ID. Repeated sends of equal content ordinarily have different IDs. Consumers should still handle redelivery.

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
- **Size limits** — Keep scheduled payloads small. Route66 passes the serialized body and properties to `ScheduleMessageAsync` and does not split large messages. For large data, send a reference to storage.
- **ID:** the `ScheduledMessage.Id` is the message's Service Bus sequence number. It only means something on the queue or topic that scheduled it, which is where cancelling sends it.
- **Withdrawing:** `CancelScheduledSendAsync`/`CancelScheduledPublishAsync` cancel by sequence number and return `true`. They return `false` if Service Bus no longer has the message (already enqueued or already cancelled), or if the ID isn't a sequence number. Service Bus warns that a cancel arriving while the message is being enqueued may not stop it, so handlers should still check that their work is needed. See [Cancelling a scheduled message](../../README.md#cancelling-a-scheduled-message).

## Receiving

The API's `Send<MakeDinner>().To("make-dinner")` route is paired with the kitchen's receive route:

```csharp
// Kitchen service, in a separate application
options.UseAzureServiceBus(connectionString, serviceBus =>
{
    serviceBus.MaxConcurrentMessages = 4;
    serviceBus.Receive<MakeDinner>().WithHandler<MakeDinnerHandler>().From("make-dinner");
    serviceBus.Publish<DinnerIsReady>().To("dinner-is-ready");
});
```

Group all types received from a queue or topic subscription in one `UseAzureServiceBus` call. Route66 creates one processor that recognises every listed type. Registering the same queue or subscription in the same namespace in a second call throws `InvalidOperationException`, even across `AddRoute66` calls on one service collection. Entity names are case-insensitive and changing credentials does not create a separate receiver.

The kitchen publishes `DinnerIsReady` to the `dinner-is-ready` topic. Give each independent subscriber its own subscription to receive a copy of every matching event.

```csharp
// Order board service
options.UseAzureServiceBus(connectionString, serviceBus =>
    serviceBus.Receive<DinnerIsReady>().WithHandler<OrderBoardProjection>()
        .From("dinner-is-ready", "order-board"));

// Notifications service
options.UseAzureServiceBus(connectionString, serviceBus =>
    serviceBus.Receive<DinnerIsReady>().WithHandler<DinnerReadyNotifier>()
        .From("dinner-is-ready", "notifications"));
```

Use the same message names on both sides. The quick start uses `MessageTypePrefix = "com.late4dtrain"`. Call `WithHandler<THandler>()` before `From` to register a concrete, closed handler as transient. Omit it for a handler already in DI or supplied by a saga mapping. Events can chain several handlers. Unnamed events use the application-wide handler list across transports. A named receiver uses only its own handlers.

A hosted service starts a `ServiceBusProcessor` in peek-lock mode for each queue or subscription. `MaxConcurrentMessages` sets its `MaxConcurrentCalls`. Values above one allow concurrent handling and out-of-order completion. Application replicas compete for messages on the same queue or subscription. Without a host, resolve the `ServiceBusReceiveLoop` singletons and call `StartAsync` and `StopAsync` yourself.

A command or query needs exactly one handler by the end of `AddRoute66`. Events go to each handler in the selected group in registration order. A failure stops the remaining handlers for that attempt.

For a subscription that requires a subscriber, use `serviceBus.Receive<DinnerIsReady>().RequireHandler().From("dinner-is-ready", "order-board")` or set `"RequireHandler": true` on the receive entry. Supply the handler through DI, a saga mapping or `WithHandler`. A missing registration fails preflight before this transport starts consuming. If DI fails to provide the handler at delivery time, the receiver pauses and abandons the fresh delivery. Repair the registration before restarting. See [required event handlers](../../README.md#require-an-event-handler-on-a-broker-receiver).

[Handler retries](../../README.md#handler-retries-and-recoverability) run inside the processor callback and keep one delivery locked. Include handling and backoff time in your lock-renewal budget. By default an enabled policy dead-letters exhausted messages as `Route66.Rejected`. A rejected query also gets a best-effort failure reply. These settings are independent of Service Bus client retries on sends.

A receiving application can opt into a [transactional inbox or outbox](../../README.md#store-registration-and-configuration). The ordinary receipt and participating business writes commit before settlement. A lost acknowledgement can cause redelivery. A committed duplicate skips ordinary callbacks and permits recovery of saved sends for that delivery. The broker settlement and database commit remain independent.

On a selected shared event or decorated saga command, the receiver validates the wire name and media type, checks the committed receipt, then releases the lookup connection before decoding fresh input. It reads the body at most once across local retries. A competing commit during decoding wins the final reservation, even if that payload became unreadable. Recovery runs without reevaluating the saga key.

The following table describes the default behavior without a policy and the fallback for `RetryExhaustionAction.TransportDefault`.

| Result | What Route66 does |
|---|---|
| Successful handling | Completes the message. For queries it sends the answer to `ReplyTo` in the `ReplyToSessionId` session first. A missing `ReplyTo` logs event 3015. |
| Remembered command or event | A [cache hit](../../README.md#messages-delivered-more-than-once) for the producer's CloudEvents `source` and `id` skips handler callbacks. For saga-only contracts selected by `UseInbox` or `UseOutbox`, it still allows recovery of pending sends. Queries, deliveries protected by inbox receipts and outbox events shared by ordinary and saga subscribers bypass the cache. |
| Committed duplicate | Skips handler callbacks, runs any applicable [recovery](../../README.md#messages-delivered-more-than-once), then completes the message on success. A recovery failure leaves the receipt committed. |
| Command or event handler throws | Abandons the message for redelivery. Repeated failures can reach `MaxDeliveryCount` and end up in the dead-letter queue. |
| Query handler throws | Sends a failure answer and completes the request. If publishing an answer fails, Route66 abandons the request and the handler can run again. |
| Handler throws `DeadLetterMessageException` | Attempts a failure reply for a query, then dead-letters with reason `Route66.Rejected` and the exception message as its description. |
| Invalid envelope, unknown type, incompatible media type or unreadable fresh body | Dead-letters the message as `Route66.Rejected`. For a readable query envelope or unknown type with `ReplyTo`, Route66 attempts a failure reply. |

Route66 accepts AMQP Data bodies. It dead-letters Value and Sequence deliveries and logs and ignores such replies. When a message is permanently rejected, a failure to create or send its reply is logged and the message is still dead-lettered. The caller may time out.

A lost lock can prevent settlement and cause redelivery. Check processor errors (event 3014) and make handlers safe to run more than once.

### Named event subscribers

To isolate two consumers in one host, bind each name to a different subscription. Use a stable application source and the same names on every replica. The board in this example has a recovery store.

```csharp
routes.Source = new Uri("urn:restaurant");
routes.EventContract<DinnerIsReady>("order-board", contract =>
{
    contract.Alias("dinner.ready.v1");
    contract.Subject("table");
    contract.StrictIdentity = true;
});
routes.UseAzureServiceBus(broker, bus =>
{
    bus.Receive<DinnerIsReady>().Endpoint("order-board")
        .WithHandler<BoardHandler>().RequireHandler().DurableRetry("order-board")
        .From("dinner-events", "board");
    bus.Receive<DinnerIsReady>().Endpoint("notifications")
        .WithHandler<NotificationHandler>().RequireHandler()
        .From("dinner-events", "notifications");
});
```

Choose `Endpoint` before `From`. It scopes `WithHandler` even when the handler comes first. A factory such as `WithHandler(sp => new BoardHandler(sp.GetRequiredService<BoardStore>()))` receives the current attempt's scope. Configuration can set `Endpoint` on each receive entry with matching keyed event handlers in DI. For named or session subscriptions supply `Topic` and `Subscription` separately or call `From(topicName, subscriptionName)`. All events on a physical receiver must agree on its case-sensitive endpoint name. Commands, queries and unnamed routes cannot share a named receiver.

The logical name also scopes cache and receipt keys. Set `RecoveryEndpoint` to that same name when enabling durable retry. A failure can then retry one subscriber without rerunning the others. Producer IDs stay unchanged. Drain outstanding unnamed work and reconcile receipts before enabling isolation. A shared receipt cannot determine which new subscriber succeeded.

### Event sessions

Enable sessions on both the topic publisher and the receiving event subscription or queue. In configuration set `UseSessions` to `true` on the corresponding publish and receive entries. Keep the same session setting across every receive entry on that entity. If a session subscription accepts a local publisher's event on the same topic and namespace, that publisher must enable sessions. Registration checks matching event types. Startup checks the final wire names, including aliases declared in later `AddRoute66` calls.

```csharp
routes.UseAzureServiceBus(broker, bus =>
{
    bus.MaxConcurrentMessages = 4;
    bus.Publish<DinnerIsReady>().UseSessions().To("dinner-events");
    bus.Receive<DinnerIsReady>().Endpoint("order-board").UseSessions()
        .WithHandler<BoardHandler>().RequireHandler().DurableRetry("order-board")
        .From("dinner-events", "board");
});

// Supply metadata where the application publishes an existing event.
using (MessageScope.BeginEvent(new EventMetadata(occurredAt, subject: "table",
    streamKey: dinnerId.ToString("N"), sequence: version)))
{
    await router.PublishAsync(ready, cancellationToken);
}
```

Import `Late4dTrain.Route66.Messaging` for the metadata types. Supply a stable stream key and a positive sequence. Immediate and scheduled sends use the stream key as `SessionId`. A mismatched or missing key on receipt causes rejection. The SDK runs one callback per session and up to `MaxConcurrentMessages` sessions at once using peek-lock and manual settlement. The processor renews the session lock for up to five minutes. Cancellation or lock loss can leave work eligible for redelivery. Startup validates required handlers before opening the receiver. Query answers retain their own dedicated queue, session ID and receive mode.

Provision session-enabled entities before deployment. `EnsureCreated()` creates missing queues and subscriptions and fails if an existing entity's session setting differs from the receiver's. New subscriptions get one correlation rule per accepted wire name and allowed subject. On subscriptions managed by Route66, provisioning adds missing rules and leaves existing ones intact. A previous broader type rule may still deliver other subjects, which the endpoint filters locally.

Session order ends at broker settlement. A handoff can let later events arrive before deferred work finishes. Check `EventOrder.Check(current, incoming)` under the projection's lock in its enlisted transaction. A false result skips a stale version. A gap requests delayed delivery using the configured retry budget. Repair a quarantined gap before resuming. Use a separate sequence per filtered stream so intentional exclusions cannot create permanent gaps.

### Durable retry and dead-letter import

To release a broker slot during a long outage, install a [recovery provider](../Late4dTrain.Route66.Recovery/README.md) and enable `DurableRetry` on the original receiver. This example assumes a registered `OrderPlaced` handler, private broker and database settings and a provisioned PostgreSQL recovery table.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:orders:reader");
    routes.UseRecovery(options => options.UsePostgreSqlStore(database));
    routes.UseAzureServiceBus(broker, bus => bus.Receive<OrderPlaced>()
        .RequireHandler()
        .DurableRetry("orders.board", importDeadLetters: true)
        .From("orders", "board"));
});
```

Use one stable logical ID for every command and event on the same queue or subscription. Specify a subscription consistently as `.From(topicName, subscriptionName)`. Registration rejects a second receiver for the same entity path, including a subscription entered as a queue path. Give replicas the same application source, ID and transport binding. Give independent consumers distinct IDs. A different queue or subscription cannot silently inherit earlier work. Keep queries off `DurableRetry`, including queries on a shared queue.

When local attempts end in a retryable failure, Route66 saves the original envelope for this endpoint. The receiver completes the message once the store confirms the handoff. If the handoff fails, it abandons the delivery or leaves the lock to expire during shutdown. A redelivery of an already stored message leaves the retry budget unchanged. The worker invokes the incoming processor for this receiver directly, so other subscriptions on the topic receive no extra copy. Explicit rejection and invalid messages still use normal broker dead-letter handling.

With `importDeadLetters: true`, the importer uses the native dead-letter subqueue for the registered queue or subscription, in peek-lock mode. For a queue use `.From("board")`. Import at the original entity. The importer abandons auto-forwarded dead letters and stops the call to avoid resuming them under the wrong endpoint.

Run import explicitly from an authorised operation. Choose a limit of 1 to 100 per call.

```csharp
var importer = provider.GetServices<ServiceBusDeadLetterImporter>()
    .Single(x => x.EndpointId == "orders.board");
var imported = await importer.ImportAsync(25, token);
```

Import stops after a receive waits two seconds without a message. The importer completes each delivery only after a confirmed store write and abandons on handoff failure. Unsupported AMQP value and sequence bodies are parked for inspection. An uncertain settlement can cause another import. Reimporting the same delivery preserves the stored record. Inspect the quarantine and reconcile business effects before resuming in [Recovery](../Late4dTrain.Route66.Recovery/README.md). Records without a readable identity cannot run.

## Queries

```csharp
// The front of house asks:
options.UseAzureServiceBus(connectionString, serviceBus =>
{
    serviceBus.AnswerQueue = "front-of-house-answers";
    serviceBus.QueryTimeout = TimeSpan.FromSeconds(10);
    serviceBus.QueryLimits = new Late4dTrain.Route66.Querying.BrokerQueryOptions
    {
        TotalTimeout = TimeSpan.FromSeconds(15),
        MaxPending = 64,
        ShutdownTimeout = TimeSpan.FromSeconds(5)
    };
    serviceBus.Query<GetDishes>().To("kitchen-queries");
});

// The kitchen answers, with an ordinary IQueryHandler<GetDishes, IReadOnlyList<Dish>>:
options.UseAzureServiceBus(connectionString, serviceBus =>
    serviceBus.Receive<GetDishes>().WithHandler<GetDishesHandler>().From("kitchen-queries"));
```

The caller needs a session-enabled `AnswerQueue` in the namespace used by the answering application. By default DI shares a receiver per connection string and queue name. Each instance selects its own session ID and sends both `ReplyTo` and `ReplyToSessionId` with the request. Queries must arrive on a queue because multiple subscriptions could produce multiple answers.

- **Receiving answers** — The first query starts a `ServiceBusSessionProcessor` in `ReceiveAndDelete` mode for that session. After a restart the caller uses a new session. Replies addressed to the old session expire.
- **Timeouts** — The reply wait starts after sending. The request TTL uses the shorter of `QueryTimeout` and the remaining total budget at publication. The answer inherits the request TTL. A timeout cannot withdraw a query already accepted by the broker.
- **Failures** — `QueryAsync` throws `QueryFailedException` for a failure answer and `QueryTimeoutException` if the wait expires. See [Queries over brokers](../../README.md#queries-over-brokers).
- **Reply format** — The answer's `cloudEvents_type` is the query's type with `.answered` or `.failed` appended. Its `cloudEvents_causationid` matches the query ID. Failure bodies contain a `QueryFailure` with `ErrorType` and `Message`.
- **Late or repeated answers** — Route66 matches the answer's causation ID to a pending query. It discards answers after timeout, caller cancellation or the first answer.
- **Shutdown** — The host stops incoming processors. The answer receiver closes when the service provider is disposed. Pass the host's stopping token to `QueryAsync` to leave earlier.

### Query limits

Set `QueryLimits` in the registration callback or configuration. Registration freezes the settings and gives the query routes in that registration their own answer session. Without this option, compatible registrations may share an answer session.

- `TotalTimeout` is optional. It bounds admission, answer receiver startup and publication, serialization, the reply wait and deserialization together. Both timeouts raise `QueryTimeoutException`. A cancelled caller receives `OperationCanceledException`. One caller leaving a shared startup does not cancel the other callers.
- `MaxPending` is optional and accepts 1–65,536 concurrent queries. Exceeding it rejects the call with `BrokerOverloadedException` and reason `pending_queries`. Waiting for an answer holds no publisher permit. Abandoned work that ignores cancellation still occupies its query slot until it exits, but its answer registration is removed immediately.
- `ShutdownTimeout` bounds retirement of the answer session during disposal and defaults to 30 seconds. Pending callers receive `ObjectDisposedException`. Both durations in `QueryLimits` accept 1 millisecond through 24 hours. Observe the host's separate shutdown budget for other clients and workers.

### Restrict query replies

Set `StrictReplies` on every receiving registration exposed to untrusted producers, including command or event receivers. An unknown type on an unnamed route can produce a failure reply. Named event endpoints never send query replies. Without either `StrictReplies` or `Replies`, a caller can select the destination and may receive internal exception details. Reserve that default for trusted traffic.

```csharp
bus.StrictReplies = new() { Queues = new[] { "kitchen-answers" } };
```

The equivalent configuration inside the `AzureServiceBus` section is

```json
{ "StrictReplies": { "Queues": ["kitchen-answers"] } }
```

Use `{ "DenyAll": true }` inside `StrictReplies` to prevent all replies. Registration freezes the allowlist. An empty policy, conflicting permissions, duplicate names or combining `StrictReplies` with `Replies` fails registration. When configuration declares `StrictReplies`, the callback can narrow the destinations or set a failure mapper on an allowlist. Clearing the policy, overriding `DenyAll` or adding destinations fails registration.

Use exact case-sensitive queue paths of at most 260 characters. Strict mode accepts letters, digits, dots, hyphens, underscores and slashes between path segments. Empty segments and relative paths are rejected. A reply also requires the Route66 session format, a GUID with 32 hexadecimal digits. Override `AllowSession` in code for another trusted convention. Sessions must still be nonblank, at most 128 characters and free of control characters. A throwing predicate denies the request.

An unapproved destination is rejected before decoding, activating a handler or allocating a sender. A deleted reply queue causes permanent rejection. A transient send failure retains the broker retry path. Use `StrictReplies.MapFailure` in code to return a `Late4dTrain.Route66.Querying.QueryFailure` with public values. A null exception denotes a rejected request. If the mapper throws or returns blank, oversized or malformed text, the receiver substitutes `route66.query_failed` and a safe message. Keep exception details and submitted addresses private.

For a custom policy, use `bus.Replies = ServiceBusQueryReplies.Allow(new[] { "kitchen-answers" })` from `Late4dTrain.Route66.AzureServiceBus`. The optional `allowSession` and `mapFailure` arguments customise session checks and public errors.

## Creating queues, topics and subscriptions

```csharp
options.UseAzureServiceBus(connectionString, serviceBus =>
{
    serviceBus.Send<MakeDinner>().To("make-dinner");
    serviceBus.Receive<MakeDinner>().WithHandler<MakeDinnerHandler>().From("make-dinner");
    serviceBus.Publish<DinnerIsReady>().To("dinner-events");
    serviceBus.Receive<DinnerIsReady>().From("dinner-events", "kitchen");
    serviceBus.Receive<DinnerCancelled>().From("dinner-events", "kitchen");
}).EnsureCreated();
```

`EnsureCreated()` creates whatever this call's routes use that doesn't exist yet, when the application starts. It's there so that a developer environment works without setting anything up first. It doesn't replace infrastructure code: create production namespaces with Terraform or Bicep, so that the application's connection string doesn't need the Manage claim.

| Route | Creates |
|---|---|
| `Send<T>().To(queue)`, `Query<T>().To(queue)`, `Receive<T>().From(queue)` | The queue |
| `AnswerQueue` | A session-enabled queue. Startup fails if an existing or concurrently created answer queue has sessions disabled. |
| `Publish<T>().To(topic)` | The topic |
| `Receive<T>().From(topic, subscription)` | The topic, and the subscription with a rule for each type received from it |

- **Startup** — Under the default sequential Generic Host startup, provisioning runs before the receive loops. Failure stops startup. Without a host, call `await serviceProvider.EnsureServiceBusEntitiesCreatedAsync()` for calls that opted in with `EnsureCreated()`.
- **Permissions:** the connection string needs the Manage claim.
- **Settings:** new queues, topics and subscriptions get Service Bus's defaults, such as a `MaxDeliveryCount` of 10. Topics need the Standard tier or above.
- **Subscription rules** select the exact `cloudEvents_type` application property. A new subscription gets one correlation filter per accepted type or type and subject pair, including configured aliases. This keeps unrelated events off the subscription. Route66 adds missing filters to existing subscriptions only when all their rules are type filters of this form. It leaves subscriptions with a default rule, custom filter or action alone.
- **Rule names** use the message type name if it fits in 50 characters, contains only letters, digits, `.`, `-` and `_`, and begins and ends with a letter or digit. Otherwise Route66 keeps the end of the sanitised name and adds eight hex characters of its hash. When nothing of the name survives, it uses `route66-<hash>`.
- **Concurrent creation and collisions** trigger a check of the rule that already owns the name. An equivalent filter counts as success. If another type owns the name, Route66 tries a stable alternate name using a longer hash. For example, `orders/ready` and `orders_ready-f6d3f354` each get their own filter. An incompatible alternate rule or a conflicting custom rule created during setup causes startup to fail without overwriting the existing rule.
- **Removing a route** removes nothing. A type rule that's no longer needed stays, and messages of that type are dead-lettered as `Route66.Rejected`.
- **Your own code:** `ServiceBusEntityCreator` does the work, and you can use it directly with your own `ServiceBusAdministrationClient`.

## Logging

| Level | What's logged |
|---|---|
| Debug | Each send, publish, schedule and query, with the message ID and the queue or topic; each answer sent; each cancellation, and each one that found nothing to cancel |
| Information | Receiving starting and stopping on each queue or subscription, receiving answers starting, and everything `EnsureCreated()` creates |
| Warning | Each dead-lettered message, with the reason; a query answered with no `ReplyTo`; a message on the answer queue that isn't a CloudEvent |
| Error | A handler failing on a received message (a command or event is abandoned, to be delivered again; a query's failure is sent back), and errors the Service Bus processors report |

Message contents are never logged. A received message's handlers run inside a logging scope with its CloudEvent `id`, `correlationid` and `causationid`. See [Logging](../../README.md#logging) for the categories and the event IDs (3000–3999 for this package).

## Receiver lifecycle

Resolve `IEnumerable<IReceiverProbe>` from `Late4dTrain.Route66.Receiving` to observe each local receiver without starting a processor or resolving its credentials. `EndpointId` is the configured subscriber or recovery ID. Assign a stable monitoring alias to unnamed receivers. `ActiveCallbacks` includes outstanding settlements. The `route66.endpoint` label on `route66.settlements` uses the configured ID when available and otherwise the physical path. Manual importers are also available through `IEnumerable<IDeadLetterImporter>`.

Inspect each registered `ServiceBusReceiveLoop.Snapshot` for its queue or subscription path (`Endpoint`), `State`, `ChangedAtUtc` and bounded `Cause`. An idle processor remains `Active`. A transient SDK error on a running processor is logged separately. An error reported after processing has unexpectedly stopped changes the state to `Faulted`. Check the entity, permissions and processor errors before restarting.

The separate `ReceivePath` snapshot tracks consecutive receive and session-accept errors, the first failure time and the most recent recovery. Handler, lock-renewal and settlement errors, cancellation and idle session-accept timeouts stay out of that count. The SDK can keep retrying on the same subscription while [Operations](../Late4dTrain.Route66.Operations.Extensions.Microsoft.DependencyInjection/README.md#health-decisions) reports a persistent fault.

The next admitted delivery clears the fault even if handling subsequently fails. On a quiet queue, capture `var observed = loop.ReceivePath` before an independent, authorised check of the same receive path. Only after that check proves intake works, call `loop.ConfirmReceivePath(observed)`. A false result means the processor state or error record changed and the evidence is stale. A restart, the SDK running flag and a successful depth read are insufficient. Keep any external verification outside the health request, with a bounded timeout.

Call `PauseAsync` to pause for pressure and drain in-flight callbacks. If a required event handler fails to resolve, the receiver pauses with cause `InvalidHandler` before requesting abandonment. Call `StartAsync` after correcting the problem to validate the registrations and resume. `StopAsync` takes precedence over a pending pause. Keep long-running handlers within the broker lock budget. A successful callback can still be followed by a failed completion and redelivery.

DI disables `AutoCompleteMessages`. Use the same setting when constructing a processor manually so that a delivery arriving during a pause stays unsettled. With automatic completion enabled, Route66 throws on a late callback to prevent the SDK from completing an unhandled delivery.

If pausing or stopping fails or is cancelled, inspect `Snapshot.Cause`. With `RetirementFailed`, late callbacks remain blocked even if the SDK is still running. Call `StopAsync` again and wait for successful retirement before restarting. Run lifecycle operations outside delivery callbacks so the processor can drain its active handlers.

## Tracing and metrics

`route66.settlements` distinguishes the local outcome of `complete`, `abandon` and `dead_letter` from the processing result. A lost lock during completion sets an error on the process span and duration metric. The original processing result remains visible.

Sends and schedules are `send {queue or topic}` and `schedule {queue or topic}` producer spans, as are queries and the answers sent back, and each received message is a `process {queue or topic}` consumer span. The process span continues the sender's trace through `cloudEvents_traceparent`. Subscriptions are named in `messaging.destination.subscription.name`, and process spans carry the delivery count and enqueued time. The metrics are the OpenTelemetry messaging ones, with `messaging.system` set to `servicebus`, and `route66.query.duration` for each query's round trip. See [Tracing and metrics](../../README.md#tracing-and-metrics).

The Service Bus client library has tracing of its own. When it's on, its spans and Route66's appear together, with Route66's process span as the child of the library's span and linked to the sender's span.

## Connections and lifetime

- **Clients** — Routes share a `ServiceBusClient` for each uncustomised connection string. Supplying a credential or `ConfigureClient` isolates the registration. The router or receive loop resolves the client and it connects on first use.
- **Senders:** one `ServiceBusSender` per route. Its identifier is the message type's class name, which shows up in Service Bus SDK logs. Answers go out through one sender per answer queue, identified as `answers`.
- **Answer receivers:** one per answer queue by default, started on the first query. Each registration using [query limits](#query-limits) has its own receiver.
- **Disposal** — The container owns the client cache and receive loops. Use `await using` for a manually built service provider with receive routes because `ServiceBusReceiveLoop` implements `IAsyncDisposable`.
- **Retries** — The configured SDK client retry policy applies to sends.
- **Tracing:** the SDK adds W3C trace context (`Diagnostic-Id`, `traceparent`) to messages when tracing is enabled.

## Not supported yet

- Sessions for command or query requests and retrieval of broker-deferred messages
- Changing or deleting existing queues, topics, subscriptions or rules
- Arbitrary per-message SDK settings for `PartitionKey`, `TimeToLive` and native `Subject`. Event subjects use `cloudEvents_subject`.

## Errors

| Situation | Thrown | Exception |
|---|---|---|
| Sending or publishing a type with no route | At dispatch | `InvalidOperationException`: `No route found for command type <FullName>` |
| Duplicate outgoing routes for one kind and type | During `AddRoute66` | `InvalidOperationException` with `Multiple routes registered for … Exactly one route is required.` |
| A second receiver for the same queue or topic subscription in one namespace | During `AddRoute66` | `InvalidOperationException` naming the entity. Move all its message types into one `UseAzureServiceBus` call. |
| Two brokered message types with the same type name | When resolving the router, receive loops or subscription rules | `InvalidOperationException` naming both types. Give one its own name with `[MessageType]`. |
| The queue or topic doesn't exist | At send | `ServiceBusException` with `Reason` `MessagingEntityNotFound` |
| Scheduling with a negative delay | When scheduling | `ArgumentOutOfRangeException`: `A delay can't be negative.` |
| The queue or topic name doesn't match `EntityPath` in the connection string | When the router is first resolved | `ArgumentException` from the Service Bus client |
| The connection string can't be parsed | When creating the client for a route, processor or provisioning | The Service Bus client rejects the malformed value. Check the configuration source without logging its contents. |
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

The [Service Bus test guide](../Late4dTrain.Route66.AzureServiceBus.Tests/README.md) covers the broker-free test suite and optional live namespace tests. The [Service Bus demo](../../demo/servicebus/README.md) shows a publisher and worker sharing the same contracts.

[deploy/azure/terraform](../../deploy/azure/terraform/README.md) creates a suitable namespace, and the Integration tests workflow runs these tests against one.
