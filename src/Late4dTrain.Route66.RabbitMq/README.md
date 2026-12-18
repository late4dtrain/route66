# Route66 RabbitMQ transport

Sends commands and queries to RabbitMQ queues and publishes events to exchanges, as [CloudEvents](../../README.md#message-format-cloudevents), and receives them from queues. A query's answer comes back through RabbitMQ's direct reply-to.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.RabbitMq` | `RabbitMqCommandTransport`, `RabbitMqEventTransport`, `RabbitMqQueryTransport`, `RabbitMqQueryChannel`, `RabbitMqConnection`, `RabbitMqReceiveLoop` and `RabbitMqEntityCreator` |
| [`Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection`](../Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md) | `UseRabbitMq`, route builders and a complete worker example |

Built on `RabbitMQ.Client` 7.2.2. [Scheduled delivery](#scheduling) requires RabbitMQ 4.4 or later and quorum queues.

## Quick start

```csharp
using System;
using Late4dTrain.Route66.DependencyInjection;
using Microsoft.Extensions.Configuration;

var rabbitMqConnection = configuration.GetConnectionString("RabbitMq")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:RabbitMq.");

services.AddRoute66(options =>
{
    options.Source = new Uri("https://late4dtrain.com/dinners");
    options.MessageTypePrefix = "com.late4dtrain";

    options.UseRabbitMq(rabbitMqConnection, rabbitMq =>
    {
        rabbitMq.Send<MakeDinner>().To("make-dinner");                          // queue
        rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");  // exchange, routing key
    });
});
```

Provide `ConnectionStrings__RabbitMq` through the environment or set `ConnectionStrings:RabbitMq` in a secret store. Provision the queue, exchange and any subscriber bindings before publishing. Inject `ICommandRouter` or `IEventRouter` (or `IRoute66Router` for both). `SendAsync` and `PublishAsync` wait for publisher confirms. A confirmed event can still have zero subscribers.

## Options

### `UseRabbitMq(string connectionString, Action<Route66RabbitMqOptions> configure)`

Call `UseRabbitMq` separately for each broker or virtual host. `Send`, `Publish` and `Query` declare outgoing routes. Only one outgoing route is allowed for a given message type and kind across all transports. `Receive` adds an independent [incoming route](#receiving).

Returns a `Route66RabbitMqBuilder`, whose `EnsureCreated()` declares the queues, exchanges and bindings the routes use; see [Declaring queues, exchanges and bindings](#declaring-queues-exchanges-and-bindings).

### Client factory

Pass a configured `RabbitMQ.Client.ConnectionFactory` to `UseRabbitMq` to customise TLS and recovery. See [configure a client factory](../Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/README.md#configure-a-client-factory) for ownership and cache scope.

### `Route66RabbitMqOptions`

| Member | Default | What it does |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | AMQP URI of the broker. Setting it inside `configure` replaces the argument. |
| `Serializer` | `SystemTextJsonMessageSerializer` | Serializes the message into the body. Its `ContentType` becomes the message's `content_type`. Applies to the routes in this `UseRabbitMq` call. |
| `Send<TCommand>().To(string queueName)` | | Sends `TCommand` straight to the queue, through the default exchange |
| `Publish<TEvent>().To(string exchangeName, string routingKey = "")` | | Publishes `TEvent` to the exchange with the routing key. Every queue bound to it for that key gets a copy. |
| `Publish<TEvent>().RequireRoute().To(exchangeName, routingKey)` | Off | Requests a broker return if no queue receives the event. Applies to [immediate and scheduled events](#requiring-a-route). |
| `Query<TQuery>().To(string queueName)` | | Sends the query `TQuery` straight to the queue of the application that answers it, and waits for the answer; see [Queries](#queries) |
| `QueryTimeout` | 30 seconds | Reply wait after sending, and upper bound on the request TTL |
| `QueryLimits` | None | Optional [total timeout and outstanding query limits](#query-limits) |
| `StrictReplies` | None | [Explicit allowlist or deny-all reply policy](#restrict-query-replies) |
| `Receive<TMessage>().From(string queueName)` | | Handles `TMessage`, a command, event or query, when it arrives on the queue; see [Receiving](#receiving) |
| `Receive<TMessage>().WithHandler<THandler>().From(queue)` | | Registers the specified handler as transient; omit `WithHandler` to use existing DI registrations, including saga handlers |
| `….From(queueName).BoundTo(string exchangeName, string bindingKey = "#")` | | For `EnsureCreated()`: binds the queue to the exchange. Can be called more than once. |
| `MaxConcurrentMessages` | `1` | Consumer workers per queue and instance, from 1 to 65,535. |
| `PrefetchCount` | `MaxConcurrentMessages` | Maximum unacknowledged deliveries per consumer, from 1 to 65,535. |
| `Capacity` | Disabled | Per-destination publisher admission and circuit breaker. See [Capacity and pooling](#capacity-and-pooling). |
| `PublisherPool` | Size 0 | Optional exclusive publisher channels shared across the registration. |
| `UseRabbitMq(…).EnsureCreated()` | Off | Declares the queues, exchanges and bindings this call's routes use at startup, if they don't exist; see [Declaring queues, exchanges and bindings](#declaring-queues-exchanges-and-bindings) |

Use an [AMQP URI](https://www.rabbitmq.com/docs/uri-spec) with `amqp` or `amqps` (TLS). URL-encode special characters in the user name, password and virtual host. `%2F` identifies the default virtual host `/`.

**Routing key:** how the exchange uses it depends on its type:

| Exchange type | Routing key |
|---|---|
| Fanout | Ignored; every bound queue gets the event. Leave it empty. |
| Direct | Must equal the binding key |
| Topic | Matched against binding patterns such as `dinner.*` |
| Headers | Ignored; bindings can match the `cloudEvents_type` header instead |

The default serializer uses System.Text.Json with its default settings, preserving property names such as `DinnerId`. A custom `IMessageSerializer` returns a string that Route66 encodes as UTF-8. Use compatible serializers on both sides.

```csharp
rabbitMq.Serializer = new MyXmlSerializer();   // ContentType => "application/xml"
```

### Settings shared with the other transports

Set both options on `AddRoute66` to control the CloudEvents metadata shared by the broker transports.

| `Route66Builder` member | Default | What it does |
|---|---|---|
| `Source` | The entry assembly's name | The CloudEvents `source`: which application sent the message. See [Setting the source](../../README.md#setting-the-source). |
| `MessageTypePrefix` | None | Names message types without `[MessageType]` as `<prefix>.<class_name>`. See [Naming message types](../../README.md#naming-message-types). |

## Delivery guarantees

| | Commands (`Send`) | Events (`Publish`) | Queries (`Query`) |
|---|---|---|---|
| Published to | The default exchange, with the queue name as routing key | The named exchange, with the routing key | The default exchange, with the queue name as routing key |
| Publisher confirms | Yes: completes when the broker confirms; a nack throws | Yes | Yes |
| Persistent | Yes | Yes | No: a query is no use after a broker restart |
| Mandatory | Yes. An unroutable message raises a `PublishException` with `IsReturn` set. | Optional with `RequireRoute()`. By default an event with no matching binding can be dropped. | Yes, as for commands. |
| Expires | No | No | At the [request TTL](#query-limits) |

Persistent messages survive a broker restart only in durable queues.

Check the broker's `max_message_size` before sending large payloads. Route66 publishes a message as a single body. Send a reference to storage for larger data.

### Requiring a route

Use mandatory publishing when an event must reach at least one queue.

```csharp
rabbitMq.Publish<DinnerIsReady>().RequireRoute().To("dinner-events", "dinner.ready");
```

If RabbitMQ returns the event, `PublishAsync` or `SchedulePublishAsync` propagates the client's `PublishReturnException` (a `PublishException` with `IsReturn` set). A scheduled event is routed at publication time. When the [outbox](../Late4dTrain.Route66.Outbox/README.md) replays a committed event, the current route applies. A return leaves the event pending for another attempt. The original handler may already have completed.

One matching queue, including a queue reached through an alternate exchange, can prevent a return. The broker cannot confirm that every expected binding exists or that a handler processed the event. Run the [read-only deployment check](../../build/broker-routes.md) for each required destination.

## Scheduling

`ScheduleSendAsync` and `SchedulePublishAsync` (see [Scheduling](../../README.md#scheduling)) use the delayed delivery that quorum queues gained in RabbitMQ 4.4. The message is published and routed straight away with an `x-opt-delivery-time` header (the delivery time in Unix milliseconds), and each quorum queue that receives it holds it until that time.

Scheduling uses the same routes as immediate dispatch. A scheduled command reaches its queue; a scheduled event reaches every bound quorum queue:

```csharp
// These types already have Send<MakeDinner>().To("make-dinner") and
// Publish<DinnerIsReady>().To("dinner-events", "dinner.ready") routes in this application.
await commandRouter.ScheduleSendAsync(new MakeDinner(dinnerId), TimeSpan.FromMinutes(5));
await eventRouter.SchedulePublishAsync(new DinnerIsReady(dinnerId), TimeSpan.FromMinutes(5));
```

**Requirements:**

- RabbitMQ 4.4 or later.
- The receiving queues must be [quorum queues](https://www.rabbitmq.com/docs/quorum-queues). Classic queues, streams, and quorum queues on older brokers ignore the header and deliver the message immediately, without any error.
- For an event, each bound queue decides for itself: a classic queue bound to the same exchange gets its copy straight away.

Queues that `EnsureCreated()` declares are quorum queues. To declare one yourself, set `x-queue-type` to `quorum`:

```csharp
await channel.QueueDeclareAsync("send-reminder", durable: true, exclusive: false, autoDelete: false,
    arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" });
```

**Behaviour:**

- The quorum queue stores and replicates the waiting messages, so they survive broker restarts.
- Commands are still mandatory, so a missing queue fails when scheduling, not at the delivery time.
- Messages that aren't delayed aren't held up behind delayed ones.
- Waiting messages count towards the queue's length limit (`x-max-length`).
- The `ScheduledMessage.Id` is the message's `message_id` (its CloudEvents `id`).
- **Withdrawing isn't possible:** quorum queues can't remove a particular waiting message, so `CancelScheduledSendAsync`/`CancelScheduledPublishAsync` always return `false`. The message is still delivered, and its handler has to recognise that its work is no longer needed. See [Cancelling a scheduled message](../../README.md#cancelling-a-scheduled-message).

Route66 uses the delivery-time header directly and requires no delayed exchange plugin.

## Receiving

The API's `Send<MakeDinner>().To("make-dinner")` route is paired with the kitchen's receive route:

```csharp
// Kitchen service
options.UseRabbitMq(connectionString, rabbitMq =>
{
    rabbitMq.MaxConcurrentMessages = 4;
    rabbitMq.Receive<MakeDinner>().WithHandler<MakeDinnerHandler>().From("make-dinner");
    rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");
});
```

The kitchen publishes `DinnerIsReady` to `dinner-events` with routing key `dinner.ready`. Configure the same message names on both sides. The quick start uses `MessageTypePrefix = "com.late4dtrain"`. The following examples use `EnsureCreated()` to declare each service's queue and binding at startup.

```csharp
// Order board service, in a separate project/process
options.UseRabbitMq(connectionString, rabbitMq =>
    rabbitMq.Receive<DinnerIsReady>().WithHandler<OrderBoardProjection>()
        .From("order-board-events").BoundTo("dinner-events", "dinner.ready")).EnsureCreated();

// Notifications service, independently deployed
options.UseRabbitMq(connectionString, rabbitMq =>
    rabbitMq.Receive<DinnerIsReady>().WithHandler<DinnerReadyNotifier>()
        .From("notification-events").BoundTo("dinner-events", "dinner.ready")).EnsureCreated();
```

Each bound queue receives a copy of a matching event. Replicas consuming from one queue share deliveries. If your infrastructure provisions the bindings, omit `EnsureCreated()` and `BoundTo`. A `BoundTo` declaration alone has no effect at runtime.

Group all types received from a queue in one `UseRabbitMq` call. Route66 creates one consumer that recognises every listed type. Registering the same queue in a second call throws `InvalidOperationException`, even across `AddRoute66` calls on one service collection. Route66 compares the broker host, effective port, virtual host and case-sensitive queue name. Changing credentials does not create a separate receiver.

Call `WithHandler<THandler>()` before `From` to register a concrete, closed handler as transient. Omit it when DI already supplies a handler, including a saga adapter. Events can chain several handlers. Unnamed events use the application-wide handler list across transports. A named receiver uses only its own handlers.

A hosted service consumes each queue on a dedicated channel on the `Route66 (receiving)` connection. `MaxConcurrentMessages` sets dispatch concurrency per queue per instance. Values above one allow out-of-order completion. Host startup fails if the broker cannot be reached. Without a host, resolve the `RabbitMqReceiveLoop` singletons and call `StartAsync` and `StopAsync` yourself.

Set `PrefetchCount` independently to buffer deliveries while handlers run. Zero would allow unlimited unacknowledged deliveries and is rejected. Start near the worker count. Budget memory for each queue's prefetched bodies and allow enough time for the slowest buffered delivery to complete before the broker acknowledgement timeout. Each delivery retains its own handler scope and settlement.

When a `BrokerOverloadedException` reaches the consumer, Route66 pauses intake before requeuing the delivery, drains current callbacks and retires the channel. After five seconds or the remaining circuit cooldown, whichever is longer, it attempts to resume. An explicit pause or stop cancels that attempt and waits for any current drain. Configure dead-letter handling for repeated failures, since rejections can count towards a quorum queue's delivery limit.

A command or query needs exactly one handler by the end of `AddRoute66`. Events go to each handler in the selected group in registration order. A failure stops the remaining handlers for that attempt.

For a queue that requires a subscriber, use `rabbitMq.Receive<DinnerIsReady>().RequireHandler().From("order-board-events")` or set `"RequireHandler": true` on the receive entry. Supply the handler through DI, a saga mapping or `WithHandler`. A missing registration fails preflight before this transport starts consuming. If DI fails to provide the handler at delivery time, the receiver pauses and requeues the fresh delivery. Repair the registration before restarting. See [required event handlers](../../README.md#require-an-event-handler-on-a-broker-receiver).

[Handler retries](../../README.md#handler-retries-and-recoverability) run on one unacknowledged delivery and occupy one consumer slot during backoff. By default an enabled policy rejects an exhausted delivery without requeue, so configure a dead-letter exchange to retain it. A rejected query also gets a best-effort failure reply. Each broker redelivery has a fresh local retry budget.

A receiving application can opt into a [transactional inbox or outbox](../../README.md#store-registration-and-configuration). The ordinary receipt and participating business writes commit before settlement. A lost acknowledgement can cause redelivery. A committed duplicate skips ordinary callbacks and permits recovery of saved sends for that delivery. The broker settlement and database commit remain independent.

On a selected shared event or decorated saga command, the receiver validates the wire name and media type, checks the committed receipt, then releases the lookup connection before decoding fresh input. It reads the body at most once across local retries. A competing commit during decoding wins the final reservation, even if that payload became unreadable. Recovery runs without reevaluating the saga key.

The following table describes the default behavior without a policy and the fallback for `RetryExhaustionAction.TransportDefault`.

| Result | What Route66 does |
|---|---|
| Successful handling | Acknowledges the delivery. For queries it first publishes the answer to `reply_to` through the default exchange. A missing `reply_to` logs a warning. |
| Remembered command or event | A [cache hit](../../README.md#messages-delivered-more-than-once) for the producer's CloudEvents `source` and `id` skips handler callbacks. For saga-only contracts selected by `UseInbox` or `UseOutbox`, it still allows recovery of pending sends. Queries, deliveries protected by inbox receipts and outbox events shared by ordinary and saga subscribers bypass the cache. |
| Committed duplicate | Skips handler callbacks, runs any applicable [recovery](../../README.md#messages-delivered-more-than-once), then acknowledges the delivery on success. A recovery failure leaves the receipt committed. |
| Command or event handler throws | Calls `BasicRejectAsync` with `requeue: true`. On RabbitMQ 4.3 and later, each such rejection counts towards a quorum queue's delivery limit. |
| Query handler throws | Sends a failure answer and acknowledges the request. If publishing an answer fails, Route66 requeues the request and the handler can run again. |
| Handler throws `DeadLetterMessageException` | Attempts a failure reply for a query, then rejects the delivery without requeue. |
| Invalid envelope, unknown type, incompatible media type or unreadable fresh body | Rejects the delivery without requeue. For a readable query envelope or unknown type with `reply_to`, Route66 attempts a failure reply. |

When a message is permanently rejected, Route66 logs any failure to create or send its reply and still rejects the delivery without requeue. The caller may time out.

Deliveries rejected without requeue and messages that reach the quorum queue's delivery limit go to the queue's dead-letter exchange if configured. Otherwise RabbitMQ drops them.

### Named event subscribers

To isolate two consumers in one host, bind each name to a different queue. Use a stable application source and the same names on every replica. The board in this example has a recovery store.

```csharp
routes.Source = new Uri("urn:restaurant");
routes.EventContract<DinnerIsReady>("order-board", contract =>
{
    contract.Alias("dinner.ready.v1");
    contract.Subject("table");
    contract.StrictIdentity = true;
});
routes.UseRabbitMq(broker, mq =>
{
    mq.Receive<DinnerIsReady>().Endpoint("order-board")
        .WithHandler<BoardHandler>().RequireHandler().DurableRetry("order-board")
        .From("board").BoundTo("dinner-events", "ready.v1").BoundTo("dinner-events", "ready.v2");
    mq.Receive<DinnerIsReady>().Endpoint("notifications")
        .WithHandler<NotificationHandler>().RequireHandler()
        .From("notifications").BoundTo("dinner-events", "ready.v2");
});
```

Choose `Endpoint` before `From`. It scopes `WithHandler` even when the handler comes first. A factory such as `WithHandler(sp => new BoardHandler(sp.GetRequiredService<BoardStore>()))` receives the current attempt's scope. Configuration can set `Endpoint` on each receive entry with matching keyed event handlers in DI. All events on a physical receiver must agree on its case-sensitive endpoint name. Commands, queries and unnamed routes cannot share a named receiver.

The logical name also scopes cache and receipt keys. Set `RecoveryEndpoint` to that same name when enabling durable retry. A failure can then retry one subscriber without rerunning the others. Producer IDs stay unchanged. Drain outstanding unnamed work and reconcile receipts before enabling isolation. A shared receipt cannot determine which new subscriber succeeded.

### Ordering a stream

Choose a fixed number of partitions. For example, hash the UTF-8 bytes of the stable stream key with SHA-256, read the first four bytes as an unsigned big-endian integer and take the remainder modulo the partition count. Route the resulting partition key to one queue per subscriber per partition. Keep the same encoding and count across all publishers. Configure that mapping at the publisher or broker. The built-in publish route has a fixed routing key per event type.

Bind all supported version keys during upgrades. A wire alias changes accepted CloudEvents names only. RabbitMQ routes on the exchange and binding key, so include every matching key in the deployment definitions or call `BoundTo` for each one as shown above. The endpoint filters validated subjects locally. Reserve one active consumer per partition through broker topology or ownership, set `MaxConcurrentMessages = 1` and give each physical queue a distinct logical name.

Under the projection's lock in its enlisted transaction, call `EventOrder.Check(current, incoming)` before applying the next version. A false result skips a stale version. A gap requests delayed delivery on a durable endpoint. Other streams can continue. Reconcile any permanent gap before resuming quarantined work. To change the partition count, pause publishers, drain queues and pending retries, reconcile projection checkpoints, change all bindings and partition maps together, then resume. Ordering applies within one stream only.

### Durable retry and dead-letter import

To release a broker slot during a long outage, install a [recovery provider](../Late4dTrain.Route66.Recovery/README.md) and enable `DurableRetry` on the original receiver. This example assumes a registered `OrderPlaced` handler, private broker and database settings and a provisioned PostgreSQL recovery table.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:orders:reader");
    routes.UseRecovery(options => options.UsePostgreSqlStore(database));
    routes.UseRabbitMq(broker, mq => mq.Receive<OrderPlaced>()
        .RequireHandler()
        .DurableRetry("orders.board", deadLetterQueue: "board.dead-letter")
        .From("board"));
});
```

Use one stable logical ID for every command and event on the same queue. Give replicas the same application source, ID and transport binding. Give independent consumers distinct IDs. A different queue cannot silently inherit earlier work. Keep queries off `DurableRetry`, including queries on a shared queue.

When local attempts end in a retryable failure, Route66 saves the original envelope for this endpoint. The receiver acknowledges the delivery once the store confirms the handoff. When the store cannot confirm it, the receive loop requeues the delivery. A redelivery of an already stored message leaves the retry budget unchanged. The worker invokes this queue’s incoming processor directly, so other queues bound to the exchange receive no extra copy. Explicit rejection and invalid messages still use normal broker dead-letter handling.

Give `deadLetterQueue` the name of a dedicated queue. When creating a new source queue, `EnsureCreated()` uses that name for both the dead-letter queue and routing key. For an existing topology, verify the original queue’s dead-letter exchange and routing key yourself. Keep the dead-letter queue separate from every live receiver, restrict publishing to trusted sources and preserve RabbitMQ’s `x-first-death-queue` and `x-last-death-queue` headers. The importer requires the first queue to match and checks the last queue when present. A failed check requeues the delivery and stops the call. Investigate a routing mismatch before repeating it.

Run import explicitly from an authorised operation. Choose a limit of 1 to 100 per call.

```csharp
var importer = provider.GetServices<RabbitMqDeadLetterImporter>()
    .Single(x => x.EndpointId == "orders.board");
var imported = await importer.ImportAsync(25, token);
```

Import stops on the first empty read. The importer acknowledges each delivery only after a confirmed store write and requeues on handoff failure. Unreadable messages without a native ID rely on a digest of the body and source for deduplication, so identical anonymous deliveries can share one inspection record. An uncertain settlement can cause another import. Reimporting the same delivery preserves the stored record. Inspect the quarantine and reconcile business effects before resuming in [Recovery](../Late4dTrain.Route66.Recovery/README.md). Records without a readable identity cannot run.

## Queries

```csharp
// The front of house asks:
options.UseRabbitMq(connectionString, rabbitMq =>
{
    rabbitMq.QueryTimeout = TimeSpan.FromSeconds(10);
    rabbitMq.QueryLimits = new Late4dTrain.Route66.Querying.BrokerQueryOptions
    {
        TotalTimeout = TimeSpan.FromSeconds(15),
        MaxPending = 64,
        ShutdownTimeout = TimeSpan.FromSeconds(5)
    };
    rabbitMq.Query<GetDrinks>().To("bar-queries");
});

// The bar answers, with an ordinary IQueryHandler<GetDrinks, IReadOnlyList<Drink>>:
options.UseRabbitMq(connectionString, rabbitMq =>
    rabbitMq.Receive<GetDrinks>().WithHandler<GetDrinksHandler>().From("bar-queries"));
```

- **Direct reply-to** — By default each publishing connection has a dedicated query channel. It consumes the pseudo-queue `amq.rabbitmq.reply-to` without acknowledgements and publishes each query on the same channel with `reply_to` set to that name. The broker routes each answer straight back to the channel. There's no answer queue to declare, and nothing is left behind when the application stops.
- **Query channel** — Route66 opens it on first use and creates a replacement if the channel is closed at the next query. Publishes on the channel are serialised and use publisher confirms. Waiting calls can time out if their reply channel is lost.
- **Timeouts** — The reply wait starts after sending. The request TTL uses the shorter of `QueryTimeout` and the remaining total budget at publication, rounded up to whole milliseconds. A timeout cannot withdraw a query already accepted by the broker.
- **Answers** — Replies go through the default exchange as transient messages with mandatory delivery disabled. If an answer arrives after the caller stops waiting, Route66 ignores it.
- **Failures** — `QueryAsync` throws `QueryFailedException` for a failure answer, `QueryTimeoutException` if the wait expires or `PublishException` with `IsReturn` set if the query cannot be routed. See [Queries over brokers](../../README.md#queries-over-brokers).
- **What an answer looks like**, for anyone watching the broker: a CloudEvent whose `cloudEvents_type` is the query's type plus `.answered` or `.failed`, whose `cloudEvents_causationid` is the query's ID, with `delivery_mode` 1 and no `expiration`. A failed answer's body is a `QueryFailure`.
- **Publishing failures** — A nack, a return or a closed channel surfaces to the caller. Route66 does not replay failed publishes during connection recovery.

### Query limits

Set `QueryLimits` in the registration callback or configuration. Registration freezes the settings and gives the query routes in that registration their own query channel. Without this option, compatible registrations may share a query channel.

- `TotalTimeout` is optional. It bounds admission, reply channel acquisition and confirmation, serialization, the reply wait and deserialization together. Both timeouts raise `QueryTimeoutException`. A cancelled caller receives `OperationCanceledException`.
- `MaxPending` is optional and accepts 1–65,536 concurrent queries. Exceeding it rejects the call with `BrokerOverloadedException` and reason `pending_queries`. Waiting for an answer holds no publisher permit. Abandoned work that ignores cancellation still occupies its query slot until it exits, but its answer registration is removed immediately.
- `ShutdownTimeout` bounds retirement of the query channel during disposal and defaults to 30 seconds. Pending callers receive `ObjectDisposedException`. Both durations in `QueryLimits` accept 1 millisecond through 24 hours. Observe the host's separate shutdown budget for other clients and workers.

### Restrict query replies

Set `StrictReplies` on every receiving registration exposed to untrusted producers, including command or event receivers. An unknown type on an unnamed route can produce a failure reply. Named event endpoints never send query replies. Without either `StrictReplies` or `Replies`, a caller can select the destination and may receive internal exception details. Reserve that default for trusted traffic.

```csharp
broker.StrictReplies = new() { DirectReplyTo = true };
```

The equivalent configuration inside the `RabbitMq` section is

```json
{ "StrictReplies": { "DirectReplyTo": true } }
```

Use `{ "DenyAll": true }` inside `StrictReplies` to prevent all replies. Registration freezes the allowlist. An empty policy, conflicting permissions, duplicate names or combining `StrictReplies` with `Replies` fails registration. When configuration declares `StrictReplies`, the callback can narrow the destinations or set a failure mapper on an allowlist. Clearing the policy, overriding `DenyAll`, enabling unconfigured `DirectReplyTo` or adding destinations fails registration.

Queue names in `Queues` are exact, case-sensitive UTF-8 strings of at most 255 bytes without control characters or surrounding whitespace. Reserve the `amq.rabbitmq.reply-to` prefix for `DirectReplyTo`. That switch authorises temporary reply addresses with a nonempty suffix without whitespace. A late answer to a removed destination can be dropped because reply publication is non-mandatory.

An unapproved destination is rejected before decoding, activating a handler or allocating a sender. Use `StrictReplies.MapFailure` in code to return a `Late4dTrain.Route66.Querying.QueryFailure` with public values. A null exception denotes a rejected request. If the mapper throws or returns blank, oversized or malformed text, the receiver substitutes `route66.query_failed` and a safe message. Keep exception details and submitted addresses private.

For a custom policy, use `broker.Replies = RabbitMqQueryReplies.Allow(directReplyTo: true)` from `Late4dTrain.Route66.RabbitMq`. The optional `queues` and `mapFailure` arguments set explicit destinations and public errors.

## Declaring queues, exchanges and bindings

```csharp
options.UseRabbitMq(connectionString, rabbitMq =>
{
    rabbitMq.Send<MakeDinner>().To("make-dinner");
    rabbitMq.Receive<MakeDinner>().WithHandler<MakeDinnerHandler>().From("make-dinner");
    rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");
    rabbitMq.Receive<DinnerIsReady>().From("kitchen-dinner-events");      // bound to dinner-events with "dinner.ready"
    rabbitMq.Receive<TableBooked>().From("kitchen-table-events")          // published by another application
        .BoundTo("table-events", "table.*");
}).EnsureCreated();
```

`EnsureCreated()` declares whatever this call's routes use that doesn't exist yet, when the application starts. It's there so that a developer environment works without setting anything up first. It doesn't replace infrastructure code: declare production queues and exchanges with Terraform or definitions, so that the application's user doesn't need the configure permission.

| Route | Declares |
|---|---|
| `Send<T>().To(queue)`, `Query<T>().To(queue)`, `Receive<T>().From(queue)` | The queue and, when creating it, its dedicated dead-letter queue first |
| `Publish<T>().To(exchange, routingKey)` | The exchange |
| `Receive<T>().From(queue).BoundTo(exchange, bindingKey)` | The exchange, and a binding from it to the queue with the binding key |
| `Receive<TEvent>().From(queue)` without `BoundTo`, for an event this call also publishes | A binding from the event's exchange to the queue, with the publishing route's routing key |

- **Queues** — `EnsureCreated()` creates durable quorum queues. The dedicated queue defaults to `<queue>.dead-letter`. A [configured import queue](#durable-retry-and-dead-letter-import) overrides that name for all declarations of the same queue on that broker and virtual host in the application. It sets the default exchange as the dead-letter exchange and uses the dead-letter queue name as the routing key. Broker policy determines delivery limits.
- **Exchanges:** durable topic exchanges. They route on the whole routing key, or on binding patterns such as `table.*`. The default binding key, `#`, matches every routing key.
- **Bindings** — Explicit `BoundTo` calls override the inferred binding for that receive route. `BoundTo` can be repeated and applies to any received message kind. With no binding and no matching publish route in the same call, a newly created event queue logs warning 4030. Existing queues and queues that already have another binding do not trigger that warning.
- **Existing queues** — Provisioning leaves their arguments untouched. Verify the dead-letter settings on any pre-provisioned queue.
- **Startup** — Under the default sequential Generic Host startup, provisioning runs before the receive loops. Failure stops startup. Without a host, call `await serviceProvider.EnsureRabbitMqEntitiesCreatedAsync()` for calls that opted in with `EnsureCreated()`.
- **Permissions:** the user needs the configure permission on the queues and exchanges. Binding also needs write permission on the queue and read permission on the exchange.
- **Existing exchanges and bindings** — Route66 checks exchanges with a passive declare and preserves existing settings. It submits bindings on each run. RabbitMQ ignores duplicate bindings.
- **Removing a route** deletes nothing.
- **Your own code:** `RabbitMqEntityCreator` does the work, and you can use it directly with a `RabbitMqConnection`.

## Configuration

`UseRabbitMq()`, without a connection string, reads the `RabbitMq` section of the configuration given to `AddRoute66`. `UseRabbitMq(section)` reads any section you give it, for a second broker. See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for the rules.

```json
{
  "Route66": {
    "MessageTypePrefix": "com.late4dtrain",
    "RabbitMq": {
      "MaxConcurrentMessages": 4,
      "QueryTimeout": "00:00:10",
      "EnsureCreated": true,
      "Send":    [ { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" } ],
      "Publish": [ { "MessageType": "com.late4dtrain.dinner_is_ready", "Exchange": "dinner-events", "RoutingKey": "dinner.ready" } ],
      "Query":   [ { "MessageType": "com.late4dtrain.get_stock", "Queue": "stock-queries" } ],
      "Receive": [
        { "MessageType": "com.late4dtrain.make_dinner", "Queue": "make-dinner" },
        { "MessageType": "com.late4dtrain.table_booked", "Queue": "kitchen-table-events", "BoundTo": [ { "Exchange": "table-events", "BindingKey": "table.*" } ] }
      ]
    }
  }
}
```

Set `Route66__RabbitMq__ConnectionString` privately through the environment. Register the handler for the received command in code before this call. To find outgoing types in a shared contracts assembly, include it with `AddMessageTypesFrom`.

```csharp
services.AddRoute66(configuration.GetSection("Route66"), routes =>
{
    routes.AddMessageTypesFrom(typeof(MakeDinner).Assembly);
    routes.UseRabbitMq();
});
```

| Setting | Same as |
|---|---|
| `ConnectionString` | The `connectionString` argument; required |
| `MaxConcurrentMessages` | `MaxConcurrentMessages` |
| `PrefetchCount` | `PrefetchCount` |
| `Capacity` | A section containing the named properties of `BrokerCapacityOptions`. |
| `PublisherPool` | A section with `Size`, `IdleTimeout`, `RentalTimeout` and `ShutdownTimeout`. Durations use `TimeSpan` syntax. |
| `QueryTimeout` | `QueryTimeout`, a `TimeSpan` such as `00:00:10` |
| `QueryLimits` | Nested `TotalTimeout`, `MaxPending` and `ShutdownTimeout`. Durations use `TimeSpan` syntax. |
| `StrictReplies` | `Queues`, `DirectReplyTo` or `DenyAll`. See [reply permissions](#restrict-query-replies). |
| `EnsureCreated` | `.EnsureCreated()` when `true` |
| `Send` | `Send<T>().To(Queue)` |
| `Publish` | `Publish<T>().To(Exchange, RoutingKey)` with optional `RoutingKey`. Set `"RequireRoute": true` on an individual entry to enable mandatory publishing. |
| `Query` | `Query<T>().To(Queue)` |
| `Receive` | `Receive<T>().From(Queue)`, with `.BoundTo(Exchange, BindingKey)` for each `BoundTo` entry. `BindingKey` defaults to `#`. For events set `Endpoint` to [isolate a subscriber](#named-event-subscribers). Set `RequireHandler` to `true` to check for a subscriber at startup. Use [`RecoveryEndpoint` and optional `DeadLetterQueue`](#durable-retry-and-dead-letter-import) for durable retry. |

`MessageType` is the CloudEvents type name. The callback can override scalar settings and set `Serializer`. Route66 adds configured routes after the callback, so a duplicate outgoing route in code and configuration fails registration.

## What a message looks like

AMQP 0-9-1 has no CloudEvents binding, so Route66 applies the conventions of the [AMQP 1.0 binding](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/amqp-protocol-binding.md) to headers. It also fills in RabbitMQ's own properties, for tools that read those:

| Property or header | Value |
|---|---|
| Body | The serialized message |
| `content_type` | The serializer's `ContentType`, e.g. `application/json` |
| `message_id` | The same value as `cloudEvents_id`. Ordinary sends create a GUID. A saga resending a stored message keeps its original ID. |
| `correlation_id` | The conversation's correlation ID; see [Correlation and causation](../../README.md#correlation-and-causation) |
| `type` | The message type name |
| `timestamp` | Supplied occurrence time in whole seconds, omitted if unknown |
| `delivery_mode` | 2 (persistent); 1 for a query or an answer |
| `reply_to` | For a query, `amq.rabbitmq.reply-to`, which the broker replaces with the asking channel's own address |
| `expiration` | For a query, the [request TTL](#query-limits) in milliseconds |
| `cloudEvents_specversion` header | `1.0` |
| `cloudEvents_id` header | The message ID |
| `cloudEvents_source` header | `Source` |
| `cloudEvents_type` header | The message type name |
| `cloudEvents_time` header | Supplied occurrence time as an RFC 3339 string in UTC with fractional seconds, omitted if unknown |
| `cloudEvents_subject`, `cloudEvents_dataschema` | Optional event subject and schema identifier |
| `cloudEvents_streamkey`, `cloudEvents_sequence` | Optional stream identity and positive sequence as strings |
| `cloudEvents_<extension>` | Bounded text metadata exposed to handlers only when approved on their contract |
| `cloudEvents_correlationid` header | The conversation's correlation ID; see [Correlation and causation](../../README.md#correlation-and-causation) |
| `cloudEvents_causationid` header | The ID of the message being handled when this one was sent. Only present when sent from a handler. |
| `cloudEvents_traceparent` header | The W3C trace context of the span that sent the message. Only present when something was traced. |
| `cloudEvents_tracestate` header | Its W3C trace state, when there is one |
| `x-opt-delivery-time` header | For a scheduled message, the delivery time in Unix milliseconds, as a long |

## Logging

| Level | What's logged |
|---|---|
| Debug | Each send, publish, schedule and query, with the message ID and the queue, or exchange and routing key; each answer sent; each attempt to cancel, which RabbitMQ can't do; each binding `EnsureCreated()` declares |
| Information | Receiving starting and stopping on each queue, and the queues and exchanges `EnsureCreated()` declares |
| Warning | Each rejected message, with the reason; an event queue `EnsureCreated()` had nothing to bind to; a query answered with no `reply_to`; an answer that isn't a CloudEvent |
| Error | A handler failing on a received message: a command or event goes back to the queue, and a query's failure is sent back |

Message contents are never logged. A received message's handlers run inside a logging scope with its CloudEvent `id`, `correlationid` and `causationid`. See [Logging](../../README.md#logging) for the categories and the event IDs (4000–4999 for this package).

The logs of one send can arrive out of order. The broker can hand a message to a consumer before it confirms the message to the sender, so the receiver's "handling" log can come before the sender's "sent" log.

## Receiver supervision

Resolve `IEnumerable<IReceiverProbe>` from `Late4dTrain.Route66.Receiving` for local lifecycle and in-flight observations without starting a consumer. `EndpointId` is the named subscriber or recovery ID. Assign a monitoring alias to unnamed receivers. `ActiveCallbacks` includes outstanding settlements. The `route66.endpoint` label on `route66.settlements` uses that ID when available and otherwise the queue name. Manual importers are also available through `IEnumerable<IDeadLetterImporter>`.

Inspect each registered `RabbitMqReceiveLoop.Snapshot` for its queue name (`Endpoint`), `State`, `ChangedAtUtc` and bounded `Cause`. A receiver can be `Active` while its queue is idle. Starting, stopping and stopped states describe local lifecycle changes. A failed initial connection still fails startup.

An unexpected consumer cancellation or channel shutdown moves the loop to `Recovering`. Route66 waits six seconds for the SDK to confirm a restored consumer. Otherwise it retires the old channel and attempts to subscribe once on a fresh channel with the same settings. Failures trigger up to five more attempts, starting at 250 ms and doubling through 4 seconds, plus up to 249 ms of jitter per wait. Check the queue, bindings and permissions if the loop reaches `Faulted`. After repairing the cause call `StartAsync` explicitly. A `RetirementFailed` cause means retirement was uncertain. Stop the process and verify the old consumer is gone before restarting.

Call `PauseAsync` to pause intake for pressure and drain current callbacks. A failed required handler resolution pauses the receiver before requesting requeue. Late deliveries remain unacknowledged for the closing channel to return to the broker. A deliberate pause suppresses automatic recovery. When capacity returns or the registration is repaired, call `StartAsync` to validate the route and resume. `StopAsync` cancels pending recovery. The host's stop deadline also reaches in-flight handlers. Repeated startup and recovery keep at most one current subscription per loop.

The receiver distinguishes a delayed initial registration from a recovery confirmation. It ignores cancellations for a previous consumer tag after recovery. If the broker cancellation request fails, tracked handlers still drain before channel disposal and the failure reaches the caller. Await shutdown before restarting and run lifecycle operations outside delivery callbacks.

## Tracing and metrics

Sends, publishes, schedules, queries and answers are `publish {destination}` producer spans, and each received message is a `process {destination}` consumer span. The process span continues the sender's trace through the `cloudEvents_traceparent` header.

Destinations follow the OpenTelemetry conventions for RabbitMQ:
- **Sending:** a command is named after its queue (`publish make-dinner`), and an event after its exchange and routing key (`publish dinner-events:dinner.ready`).
- **Processing:** the name adds the queue (`process dinner-events:dinner.ready:kitchen-dinner-events`), but a command's queue appears only once.
- **Answers:** every direct reply-to address is named `amq.rabbitmq.reply-to` (`publish amq.rabbitmq.reply-to`), with `messaging.destination.temporary` set, since each channel's address is different.

The metrics use `messaging.system` set to `rabbitmq`. `route66.query.duration` measures each query's round trip. `route66.settlements` reports each local `ack`, `requeue` or `reject` outcome separately from processing. See [Tracing and metrics](../../README.md#tracing-and-metrics).

## Capacity and pooling

Set these options inside `UseRabbitMq`. The numbers below illustrate one registration and should be tuned against your broker, workload and replica count.

```csharp
broker.MaxConcurrentMessages = 4;
broker.PrefetchCount = 8;
broker.PublisherPool.Size = 4;
broker.Capacity = new Late4dTrain.Route66.Capacity.BrokerCapacityOptions
{
    MaxInFlight = 4,
    QueueLimit = 8,
    AdmissionTimeout = TimeSpan.FromSeconds(2),
    RatePerSecond = 100,
    Burst = 20
};
```

Commands and queries to the same queue share admission. Events use the exchange and routing key. Each destination has its own budget in each registration and process. Allocate the total process budget across destinations and multiply by replicas when sizing the broker. Admission precedes serialization. A batch uses one slot and one rate token per item. Query admission ends at publisher confirmation, before waiting for the answer. Set both rate and burst to zero to disable rate limiting.

An exhausted queue, expired wait or open circuit throws `BrokerOverloadedException`. These admission rejections contribute to `route66.admission.rejected` and do not start a broker send span or increment `messaging.client.sent.messages`. Transient connection failures, timeouts, resource errors and negative acknowledgements count towards the circuit. Mandatory returns, caller cancellations and local validation errors are excluded. After `BreakDuration` plus jitter, one probe can attempt a publish. Route66 never automatically retries an ambiguous publish.

The pool bounds ordinary publishing channels across destinations on one connection. Set `Size` from 1 to 65,535 and leave room below the broker's channel limit for queries, replies and administration. Size 0 keeps per-send channels. `RentalTimeout` (10 seconds) covers both waiting and channel setup. Expiry raises `BrokerOverloadedException` with reason `channel-timeout`. Use `Capacity` alongside the pool to bound queued work before serialization. `IdleTimeout` (one minute) is checked at checkout. `ShutdownTimeout` (30 seconds) bounds the drain before forced retirement. All durations accept 1 through 2,147,483,647 milliseconds.

Each checkout grants exclusive use through confirmation. An interrupted or failed publish retires its channel. Shutdown and reconnection invalidate older rentals even if the SDK recovers the same objects. Consumers and direct reply-to use their own channels. Query answers bypass the pool so a saturated pool cannot block settlement. Track rentals with `route66.rabbitmq.channel.rental.duration` and the `route66.rabbitmq.channels.*` instruments for created, rented, discarded and in-use channels.

### Explicit batches

Resolve `Late4dTrain.Route66.Batching.IBatchRouter` for immediate, top-level `SendBatchAsync` or `PublishBatchAsync` calls on a single route. Route66 validates every item and counts encoded properties, body, routing and AMQP frame overhead against `BatchLimits`. Oversized headers must also fit the broker's negotiated frame size. A batch uses one exclusive channel, including when pooling is disabled. The broker confirms each publish separately in input order. Commands and events with `RequireRoute()` remain mandatory.

Check each result before retrying. A nack or mandatory return marks the item `Failed`. Lost confirmation leaves it `Unknown`. A connection interruption between items stops the batch even if the SDK recovers its channel. Remaining items stay `Unattempted`. Cancellation after dispatch starts exposes the same indexed outcomes on `BatchCanceledException.Outcomes`. Keep original message IDs and use idempotent consumers for uncertain sends. Batches are non-atomic. Use existing transactional and outbox APIs inside handlers.

## Connections and lifetime

- **Connections** — By default DI caches up to two connections per URI, `Route66` for publishing and `Route66 (receiving)` for consuming. Supplying a factory, enabling pooling or setting capacity creates separate cache identities per registration. Both connections open on demand.
- **When they open:** the publishing connection opens on the first send, so an application that only sends starts without a reachable broker. One that receives, or uses `EnsureCreated()`, opens its connection as the host starts, and the start fails if the broker can't be reached.
- **Answers** to received queries go out on the *publishing* connection, so an application that only answers queries still holds both.
- **Recovery** — URI registrations retain RabbitMQ.Client defaults. Factory registrations retain the application's explicit recovery settings. With automatic recovery disabled, the next channel request replaces a closed connection. An interrupted publish still fails and is never automatically repeated.
- **Channels** — Each ordinary send opens a confirmed channel by default. [Capacity and pooling](#capacity-and-pooling) explains how to opt into reuse. Queries share the connection's dedicated query channel unless a registration specifies [query limits](#query-limits).
- **Disposal** — The container owns connections, query channels and receive loops. Use `await using` for a manually built provider with receive routes because `RabbitMqReceiveLoop` implements `IAsyncDisposable`.
- **Startup failures** — If setting prefetch or starting a consumer fails or is cancelled, Route66 disposes that channel. A later start or query opens a new channel.
- **Shutdown** — The consumer stops accepting deliveries and drains tracked work before closing the channel. Cancelling the stop token interrupts pending retry delays and signals running handlers. Handlers that ignore cancellation can still delay shutdown. Channel disposal also runs if stopping fails.
- **Tracing:** RabbitMQ.Client adds W3C trace context headers when tracing is enabled.

## Not supported yet

- Broker-managed delayed redelivery. Use [durable retry](#durable-retry-and-dead-letter-import) to store delayed attempts in the application’s database.
- Changing or deleting existing queues, exchanges or bindings
- Per-message settings, such as priority, beyond a query's `expiration` and `reply_to`
- Reusing channels across sends, for higher throughput

## Errors

| Situation | Thrown | Exception |
|---|---|---|
| Sending or publishing a type with no route | At dispatch | `InvalidOperationException`: `No route found for command type <FullName>` |
| Duplicate outgoing routes for one kind and type | During `AddRoute66` | `InvalidOperationException` with `Multiple routes registered for … Exactly one route is required.` |
| Zero `MaxConcurrentMessages` | During `AddRoute66` or manual receive loop construction | Registration throws `InvalidOperationException`. The `RabbitMqReceiveLoop` constructor throws `ArgumentOutOfRangeException`. |
| A second receiver for the same queue on the same broker and virtual host | During `AddRoute66` | `InvalidOperationException` naming the queue. Move all its message types into one `UseRabbitMq` call. |
| Two brokered message types with the same type name | When resolving the router or receive loops | `InvalidOperationException` naming both types. Give one its own name with `[MessageType]`. |
| The connection string isn't an `amqp` or `amqps` URI | When resolving the router, receive loops or provisioning | `UriFormatException` or `ArgumentException` |
| A command's queue doesn't exist | At send | `PublishException` with `IsReturn` set |
| A required event is unroutable | At publication or scheduling | `PublishException` with `IsReturn` set |
| An event's exchange doesn't exist | At send | `AlreadyClosedException`: `404 NOT_FOUND - no exchange '<name>'` |
| Scheduling with a negative delay | When scheduling | `ArgumentOutOfRangeException`: `A delay can't be negative.` |
| The broker is unreachable | At the first send, or when receiving starts | `BrokerUnreachableException` |
| A received command or query has no handler | During `AddRoute66` | `InvalidOperationException`: `No command handler registered for command type <FullName>` (or `query`) |
| It has more than one | During `AddRoute66` | `InvalidOperationException`: `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` (or `query`) |
| `QueryTimeout` isn't positive, with query routes | During `AddRoute66` | `InvalidOperationException`: `QueryTimeout is <value>; it must be positive.` |
| `Query<T>()` for a type that isn't an `IQuery<TResult>` | During `AddRoute66` | `InvalidOperationException`: `Query<T>() has to be a query, an IQuery<TResult>; <FullName> isn't.` |
| Receiving a type that's no command, event or query | During `AddRoute66` | `InvalidOperationException`: `Only commands, events and queries can be received; <FullName> is none of them.` |
| A query's queue doesn't exist | From `QueryAsync`, at publish time | `PublishException` with `IsReturn` set |
| No answer within `QueryTimeout` | From `QueryAsync` | `QueryTimeoutException`, a `TimeoutException` |
| The answering handler threw, or couldn't read the query | From `QueryAsync` | `QueryFailedException`, with `ErrorType`, `ErrorMessage` and `AnsweredBy` |
| `EnsureCreated()` without the configure permission | At startup | `OperationInterruptedException`: `403 ACCESS_REFUSED` |

## Testing

[The RabbitMQ tests](../Late4dTrain.Route66.RabbitMq.Tests/README.md) include broker-free registration and message handling checks. Broker integration tests run only when configured. The [RabbitMQ demo](../../demo/rabbitmq/README.md) includes a local broker setup.
