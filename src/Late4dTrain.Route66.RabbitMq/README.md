# Route66 RabbitMQ transport

Sends commands and queries to RabbitMQ queues and publishes events to exchanges, as [CloudEvents](../../README.md#message-format-cloudevents), and receives them from queues. A query's answer comes back through RabbitMQ's direct reply-to.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.RabbitMq` | `RabbitMqCommandTransport`, `RabbitMqEventTransport`, `RabbitMqQueryTransport`, `RabbitMqQueryChannel`, `RabbitMqConnection` |
| `Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection` | `UseRabbitMq`, `Route66RabbitMqOptions` and the route builders |

Built on `RabbitMQ.Client` 7.2.2. Tested against RabbitMQ 4.4.

## Quick start

```csharp
services.AddRoute66(options =>
{
    options.Source = new Uri("https://late4dtrain.com/dinners");
    options.MessageTypePrefix = "com.late4dtrain";

    options.UseRabbitMq(configuration.GetConnectionString("RabbitMq")!, rabbitMq =>
    {
        rabbitMq.Send<MakeDinner>().To("make-dinner");                          // queue
        rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");  // exchange, routing key
    });
});
```

Then inject `ICommandRouter`/`IEventRouter` (or `IRoute66Router`) and call `SendAsync` or `PublishAsync`. The task completes once the broker has confirmed the message.

## Options

### `UseRabbitMq(string connectionString, Action<Route66RabbitMqOptions> configure)`

Runs `configure` once and adds a route for every `Send`, `Publish` and `Query` in it. To use more than one broker or virtual host, call `UseRabbitMq` once per connection string. Each message type can still be routed only once across all transports.

Returns a `Route66RabbitMqBuilder`, whose `EnsureCreated()` declares the queues, exchanges and bindings the routes use; see [Declaring queues, exchanges and bindings](#declaring-queues-exchanges-and-bindings).

### `Route66RabbitMqOptions`

| Member | Default | What it does |
|---|---|---|
| `ConnectionString` | The `connectionString` argument | AMQP URI of the broker. Setting it inside `configure` replaces the argument. |
| `Serializer` | `SystemTextJsonMessageSerializer` | Serializes the message into the body. Its `ContentType` becomes the message's `content_type`. Applies to the routes in this `UseRabbitMq` call. |
| `Send<TCommand>().To(string queueName)` | | Sends `TCommand` straight to the queue, through the default exchange |
| `Publish<TEvent>().To(string exchangeName, string routingKey = "")` | | Publishes `TEvent` to the exchange with the routing key. Every queue bound to it for that key gets a copy. |
| `Query<TQuery>().To(string queueName)` | | Sends the query `TQuery` straight to the queue of the application that answers it, and waits for the answer; see [Queries](#queries) |
| `QueryTimeout` | 30 seconds | How long `QueryAsync` waits for an answer before throwing `QueryTimeoutException`; also the query's `expiration` |
| `Receive<TMessage>().From(string queueName)` | | Handles `TMessage`, a command, event or query, when it arrives on the queue; see [Receiving](#receiving) |
| `Receive<TMessage>().WithHandler<THandler>().From(queue)` | | Registers the specified handler as transient; omit `WithHandler` to use existing DI registrations, including saga handlers |
| `….From(queueName).BoundTo(string exchangeName, string bindingKey = "#")` | | For `EnsureCreated()`: binds the queue to the exchange. Can be called more than once. |
| `MaxConcurrentMessages` | `1` | How many received messages each queue handles at once, and how many unacknowledged messages it prefetches. A `ushort`, so at most 65,535. |
| `UseRabbitMq(…).EnsureCreated()` | Off | Declares the queues, exchanges and bindings this call's routes use at startup, if they don't exist; see [Declaring queues, exchanges and bindings](#declaring-queues-exchanges-and-bindings) |

**Connection string:** an [AMQP URI](https://www.rabbitmq.com/docs/uri-spec):

| Connection string | Virtual host | TLS | Port |
|---|---|---|---|
| `amqp://user:password@host:5672/` | `/` | No | 5672 |
| `amqp://user:password@host/dinners` | `dinners` | No | 5672 |
| `amqps://user:password@host/dinners` | `dinners` | Yes | 5671 |

URL-encode special characters in the user name, password and virtual host; `%2F` is the default virtual host `/`. Any scheme other than `amqp` or `amqps` fails.

**Routing key:** how the exchange uses it depends on its type:

| Exchange type | Routing key |
|---|---|
| Fanout | Ignored; every bound queue gets the event. Leave it empty. |
| Direct | Must equal the binding key |
| Topic | Matched against binding patterns such as `dinner.*` |
| Headers | Ignored; bindings can match the `cloudEvents_type` header instead |

**Serializer:** the default uses System.Text.Json with its default settings, so properties keep their .NET names (`DinnerId`, not `dinnerId`). To change that, or to use another format, assign any `IMessageSerializer`:

```csharp
rabbitMq.Serializer = new MyProtobufSerializer();   // ContentType => "application/x-protobuf"
```

### Settings shared with the other transports

These are set on `AddRoute66`, not here, and apply to every broker transport. Both describe the CloudEvents sent:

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
| Mandatory | Yes: if no queue receives it, the send throws `PublishReturnException` | No: an event with no bound queue is dropped, because it has no subscribers | Yes, as commands |
| Expires | No | No | After `QueryTimeout` |

Persistent messages survive a broker restart only in durable queues.

A message's body is bounded by the broker's `max_message_size`, 128 MiB by default in RabbitMQ 4 and often lowered. Quorum queues, which `EnsureCreated()` declares, keep messages in memory as well as on disk, so keep bodies small and put large payloads in storage the message points to.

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

Route66 doesn't use the `rabbitmq_delayed_message_exchange` plugin. Team RabbitMQ no longer maintains it, the repository was archived in September 2026, and its README points to quorum queues instead.

## Receiving

The API's `Send<MakeDinner>().To("make-dinner")` route is paired with the kitchen's receive route:

```csharp
// Kitchen service
options.UseRabbitMq(connectionString, rabbitMq =>
{
    rabbitMq.MaxConcurrentMessages = 4;
    rabbitMq.Receive<MakeDinner>().WithHandler<MakeDinnerHandler>().From("make-dinner"); // the command's queue
});
```

The kitchen publishes `DinnerIsReady` to `dinner-events` with routing key `dinner.ready`. Each receiving service declares its own queue and binds it to that same exchange and key:

```csharp
// Order board service, in a separate project/process
options.UseRabbitMq(connectionString, rabbitMq =>
    rabbitMq.Receive<DinnerIsReady>().WithHandler<OrderBoardProjection>()
        .From("order-board-events").BoundTo("dinner-events", "dinner.ready"));

// Notifications service, independently deployed
options.UseRabbitMq(connectionString, rabbitMq =>
    rabbitMq.Receive<DinnerIsReady>().WithHandler<DinnerReadyNotifier>()
        .From("notification-events").BoundTo("dinner-events", "dinner.ready"));
```

Both queues receive a copy of each matching event. Multiple instances sharing one queue divide that queue's messages; use a distinct queue per service that needs its own copy.

Group all message types received from one queue in the same `UseRabbitMq` call. Registering the same queue on the same broker and virtual host in separate calls throws during registration, even across `AddRoute66` calls. Otherwise competing consumers could reject each other's messages.

`WithHandler<THandler>()` registers that handler as transient for the selected message. Omit it for a handler already registered in DI or supplied by a saga mapping. More than one `WithHandler` is valid for an event. Handler services are shared by all transports in the application; the receive declaration does not filter execution by transport.

- **Consuming:** each queue is consumed on its own channel, with prefetch and dispatch concurrency set to `MaxConcurrentMessages`. Receiving uses its own connection, named `Route66 (receiving)`, as RabbitMQ recommends, so flow control on publishing can't hold up consumers. A hosted service starts consuming when the host starts, failing the start if the broker can't be reached, and stops when the host stops, after the messages being handled have finished. Without a host, resolve the `RabbitMqReceiveLoop` singletons and call `StartAsync`/`StopAsync` yourself.
- **Handled:** the message is acknowledged.
- **Can never be handled:** the message is rejected without requeue. With a dead-letter exchange on the queue it is dead-lettered; otherwise it is dropped. That covers a message that isn't a CloudEvent, has a type this queue doesn't receive, has a different content type, or has data that can't be read.
- **Already handled:** with [`RememberHandledMessages`](../../README.md#messages-delivered-more-than-once), a message this application has already handled is acknowledged without running its handlers again.
- **A command's or event's handler throws:** the message is returned to the queue and delivered again, at once and with no back-off, so it takes a prefetch slot continuously — with `MaxConcurrentMessages` at 1, a message that always fails stalls its queue completely. Quorum queues dead-letter or drop it once it reaches the delivery limit; classic queues have no limit, so it is retried forever. Use quorum queues with a dead-letter exchange.
- **A query's handler throws:** the failure goes back to the caller and the message is acknowledged. It isn't delivered again: it has been answered. A query that can never be read is answered with a failure *and* rejected.
- **A handler throws `DeadLetterMessageException`:** Route66 rejects the delivery without requeue, so it goes to the queue's dead-letter exchange immediately. If the queue has no dead-letter exchange, RabbitMQ drops it. A query also gets a failed answer before this rejection.
- **Already handled** applies to commands and events only. A query is never skipped, even with `RememberHandledMessages` on, because the caller is waiting for an answer.
- **Concurrency and ordering:** above 1, a queue's handlers run concurrently and its messages are no longer handled in order. The value applies to every queue in the same `UseRabbitMq` call, and is the prefetch for each instance separately, so several instances multiply it.
- **Handlers:** a received command or query needs exactly one handler, checked during `AddRoute66`. A received event goes to all of its handlers, each with the CloudEvent's IDs on its context. See [Receiving from brokers](../../README.md#receiving-from-brokers).
- **Queries:** answered to the query's `reply_to` through the default exchange, then acknowledged. A failing handler's error is sent back instead, and the query is acknowledged: it has been answered. See [Queries](#queries).

## Queries

```csharp
// The front of house asks:
options.UseRabbitMq(connectionString, rabbitMq =>
{
    rabbitMq.QueryTimeout = TimeSpan.FromSeconds(10);
    rabbitMq.Query<GetDrinks>().To("bar-queries");
});

// The bar answers, with an ordinary IQueryHandler<GetDrinks, IReadOnlyList<Drink>>:
options.UseRabbitMq(connectionString, rabbitMq => rabbitMq.Receive<GetDrinks>().From("bar-queries"));
```

- **Direct reply-to:** the asking application has one query channel per connection string, on its publishing connection. It consumes the pseudo-queue `amq.rabbitmq.reply-to` on it, without acknowledgements, and publishes every query on it with `reply_to` set to that name. The broker routes each answer straight back to the channel. There's no answer queue to declare, and nothing is left behind when the application stops.
- **The query channel:** opened on the first query, and again after it closes. Queries waiting for answers on a channel that closed time out. Queries are published on it one at a time, with publisher confirms.
- **Lifetimes:** the query's `expiration` is `QueryTimeout`, so it isn't answered after nobody is waiting. Quorum queues drop it once it expires.
- **Answers** go through the default exchange, not mandatory and not persistent: an answer for a query that has stopped waiting is dropped by the broker.
- **Failures and timeouts:** `QueryAsync` throws `QueryFailedException` when the answering handler threw, `QueryTimeoutException` when no answer came within `QueryTimeout`, and `PublishReturnException` at once when the queue doesn't exist. See [Queries over brokers](../../README.md#queries-over-brokers).
- **What an answer looks like**, for anyone watching the broker: a CloudEvent whose `cloudEvents_type` is the query's type plus `.answered` or `.failed`, whose `cloudEvents_causationid` is the query's ID, with `delivery_mode` 1 and no `expiration`. A failed answer's body is a `QueryFailure`.
- **Several instances** need no coordination: each one's channel gets its own reply address from the broker, so answers can't go to the wrong instance.
- **If the connection drops** the channel is reopened on the next query, not eagerly. Queries already waiting don't fail fast — their reply address died with the channel, so no answer can reach them and they end in a timeout.
- **Not retried:** a publish is attempted once. A nack, a return or a closed channel surfaces to the caller; connection recovery doesn't replay it.

## Declaring queues, exchanges and bindings

```csharp
options.UseRabbitMq(connectionString, rabbitMq =>
{
    rabbitMq.Send<MakeDinner>().To("make-dinner");
    rabbitMq.Receive<MakeDinner>().From("make-dinner");
    rabbitMq.Publish<DinnerIsReady>().To("dinner-events", "dinner.ready");
    rabbitMq.Receive<DinnerIsReady>().From("kitchen-dinner-events");      // bound to dinner-events with "dinner.ready"
    rabbitMq.Receive<DinnerIsReady>().From("order-board-events")           // a separate service gets its own copy
        .BoundTo("dinner-events", "dinner.ready");
    rabbitMq.Receive<TableBooked>().From("kitchen-table-events")          // published by another application
        .BoundTo("table-events", "table.*");
}).EnsureCreated();
```

`EnsureCreated()` declares whatever this call's routes use that doesn't exist yet, when the application starts. It's there so that a developer environment works without setting anything up first. It doesn't replace infrastructure code: declare production queues and exchanges with Terraform or definitions, so that the application's user doesn't need the configure permission.

| Route | Declares |
|---|---|
| `Send<T>().To(queue)`, `Query<T>().To(queue)`, `Receive<T>().From(queue)` | The queue, and, when it creates the queue, its dead-letter queue `<queue>.dead-letter` first |
| `Publish<T>().To(exchange, routingKey)` | The exchange |
| `Receive<T>().From(queue).BoundTo(exchange, bindingKey)` | The exchange, and a binding from it to the queue with the binding key |
| `Receive<TEvent>().From(queue)` without `BoundTo`, for an event this call also publishes | A binding from the event's exchange to the queue, with the publishing route's routing key |

- **Queues:** durable [quorum queues](https://www.rabbitmq.com/docs/quorum-queues), which [scheduling](#scheduling) and the delivery limit need. Each one dead-letters to its own `<queue>.dead-letter` queue (also a durable quorum queue), through the default exchange. So rejected messages, and messages that reach the delivery limit (20 by default), are kept there instead of being dropped.
- **Exchanges:** durable topic exchanges. They route on the whole routing key, or on binding patterns such as `table.*`. The default binding key, `#`, matches every routing key.
- **Bindings:** for an event that another application publishes, say where it's published with `BoundTo`. Without `BoundTo` or a `Publish` route for the event in the same `UseRabbitMq` call, the queue is declared but not bound to anything, and a warning is logged, since no events will reach it. The warning is logged only on the run that creates the queue, so it won't appear again after a restart. `BoundTo` applies to any receive route, not just events, and a queue that already has one binding is never warned about, even if another event it receives has none.
- **An existing queue keeps its arguments.** The dead-letter queue and the `x-dead-letter-exchange` arguments are set only when `EnsureCreated()` creates the queue itself. A queue declared by hand, or by an earlier version of the application, without those arguments keeps them unset — and rejected messages are then dropped rather than dead-lettered, whatever this table promises.
- **When:** a hosted service declares them as the host starts, before any other hosted service, so before anything is received. If it fails, the host doesn't start. Without the Generic Host, call `await serviceProvider.EnsureRabbitMqEntitiesCreatedAsync()`.
- **Permissions:** the user needs the configure permission on the queues and exchanges. Binding also needs write permission on the queue and read permission on the exchange.
- **What exists is left alone:** each queue and exchange is checked with a passive declare first. One that exists keeps its type and arguments, even if they differ from the ones above, because declaring it with different arguments would fail. Bindings are always declared; RabbitMQ ignores one that already exists.
- **Removing a route** deletes nothing.
- **Your own code:** `RabbitMqEntityCreator` does the work, and you can use it directly with a `RabbitMqConnection`.

## Configuration

`UseRabbitMq()`, without a connection string, reads the `RabbitMq` section of the configuration given to `AddRoute66`. `UseRabbitMq(section)` reads any section you give it, for a second broker. See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for the rules.

```json
"RabbitMq": {
  "ConnectionString": "amqp://user:password@host/dinners",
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
```

| Setting | Same as |
|---|---|
| `ConnectionString` | The `connectionString` argument; required |
| `MaxConcurrentMessages` | `MaxConcurrentMessages` |
| `QueryTimeout` | `QueryTimeout`, a `TimeSpan` such as `00:00:10` |
| `EnsureCreated` | `.EnsureCreated()` when `true` |
| `Send` | `Send<T>().To(Queue)` |
| `Publish` | `Publish<T>().To(Exchange, RoutingKey)`; `RoutingKey` is optional |
| `Query` | `Query<T>().To(Queue)` |
| `Receive` | `Receive<T>().From(Queue)`, with `.BoundTo(Exchange, BindingKey)` for each `BoundTo` entry; `BindingKey` defaults to `#` |

`MessageType` is the message's CloudEvents type name. `Serializer` can only be set in code, in the callback, which runs after the section is read.

## What a message looks like

AMQP 0-9-1 has no CloudEvents binding, so Route66 applies the conventions of the [AMQP 1.0 binding](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/amqp-protocol-binding.md) to headers. It also fills in RabbitMQ's own properties, for tools that read those:

| Property or header | Value |
|---|---|
| Body | The serialized message |
| `content_type` | The serializer's `ContentType`, e.g. `application/json` |
| `message_id` | A new GUID for every send; the same value as `cloudEvents_id` |
| `correlation_id` | The conversation's correlation ID; see [Correlation and causation](../../README.md#correlation-and-causation) |
| `type` | The message type name |
| `timestamp` | When it was sent, in whole seconds |
| `delivery_mode` | 2 (persistent); 1 for a query or an answer |
| `reply_to` | For a query, `amq.rabbitmq.reply-to`, which the broker replaces with the asking channel's own address |
| `expiration` | For a query, `QueryTimeout` in milliseconds |
| `cloudEvents_specversion` header | `1.0` |
| `cloudEvents_id` header | The message ID |
| `cloudEvents_source` header | `Source` |
| `cloudEvents_type` header | The message type name |
| `cloudEvents_time` header | When it was sent, as an RFC 3339 string in UTC, with fractional seconds |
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

## Tracing and metrics

Sends, publishes, schedules, queries and answers are `publish {destination}` producer spans, and each received message is a `process {destination}` consumer span. The process span continues the sender's trace through the `cloudEvents_traceparent` header.

Destinations follow the OpenTelemetry conventions for RabbitMQ:
- **Sending:** a command is named after its queue (`publish make-dinner`), and an event after its exchange and routing key (`publish dinner-events:dinner.ready`).
- **Processing:** the name adds the queue (`process dinner-events:dinner.ready:kitchen-dinner-events`), but a command's queue appears only once.
- **Answers:** every direct reply-to address is named `amq.rabbitmq.reply-to` (`publish amq.rabbitmq.reply-to`), with `messaging.destination.temporary` set, since each channel's address is different.

The metrics are the OpenTelemetry messaging ones, with `messaging.system` set to `rabbitmq`, and `route66.query.duration` for each query's round trip. See [Tracing and metrics](../../README.md#tracing-and-metrics).

## Connections and lifetime

- **Connections:** two per connection string, both shared by the routes that use them: one for publishing, named `Route66`, and one for consuming, named `Route66 (receiving)`.
- **When they open:** the publishing connection opens on the first send, so an application that only sends starts without a reachable broker. One that receives, or uses `EnsureCreated()`, opens its connection as the host starts, and the start fails if the broker can't be reached.
- **Answers** to received queries go out on the *publishing* connection, so an application that only answers queries still holds both.
- **Recovery:** RabbitMQ.Client's defaults apply, including automatic connection recovery.
- **Channels:** each send opens its own channel and closes it afterwards, because channels can't be shared between threads. A failed send closes only its own channel; the connection stays open. Queries are the exception: they share the connection's query channel, where their answers come back.
- **Disposal:** the DI container owns the connections and closes them when the service provider is disposed, synchronously or asynchronously.
- **Shutdown:** stopping waits for the messages being handled, without a timeout of its own, so a handler that never returns holds shutdown until the host's own timeout fires. A failure while acknowledging or rejecting a message surfaces from the stop, not from the handler.
- **Tracing:** RabbitMQ.Client adds W3C trace context headers when tracing is enabled.

## Not supported yet

- Retrying a failed message after a delay rather than straight away
- Changing or deleting existing queues, exchanges or bindings
- `ConnectionFactory` settings beyond the URI, such as client certificates or a custom recovery interval, when set up through `UseRabbitMq`. `RabbitMqConnection` itself takes a fully configured `ConnectionFactory`, so a transport built by hand can use any of them.
- Per-message settings, such as priority, beyond a query's `expiration` and `reply_to`
- Reusing channels across sends, for higher throughput

## Errors

| Situation | Thrown | Exception |
|---|---|---|
| Sending or publishing a type with no route | At dispatch | `InvalidOperationException`: `No route found for command type <FullName>` |
| The same message type routed twice, by any transports | During `AddRoute66` | `InvalidOperationException`: `Multiple routes registered for … Exactly one route is required.` |
| Two brokered message types with the same type name | When the router is first resolved | `InvalidOperationException`: `Message types <A> and <B> are both named "<name>". Give one of them its own name with [MessageType].` |
| The connection string isn't an `amqp://` or `amqps://` URI | When the router is first resolved | `UriFormatException`, or `ArgumentException`: `Wrong scheme in AMQP URI` |
| A command's queue doesn't exist | At send | `PublishReturnException` (a `PublishException` with `IsReturn` set): `312 NO_ROUTE` |
| An event's exchange doesn't exist | At send | `AlreadyClosedException`: `404 NOT_FOUND - no exchange '<name>'` |
| Scheduling with a negative delay | When scheduling | `ArgumentOutOfRangeException`: `A delay can't be negative.` |
| The broker is unreachable | At the first send, or when receiving starts | `BrokerUnreachableException` |
| A received command or query has no handler | During `AddRoute66` | `InvalidOperationException`: `No command handler registered for command type <FullName>` (or `query`) |
| It has more than one | During `AddRoute66` | `InvalidOperationException`: `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` (or `query`) |
| `QueryTimeout` isn't positive, with query routes | During `AddRoute66` | `InvalidOperationException`: `QueryTimeout is <value>; it must be positive.` |
| `Query<T>()` for a type that isn't an `IQuery<TResult>` | During `AddRoute66` | `InvalidOperationException`: `Query<T>() has to be a query, an IQuery<TResult>; <FullName> isn't.` |
| Receiving a type that's no command, event or query | During `AddRoute66` | `InvalidOperationException`: `Only commands, events and queries can be received; <FullName> is none of them.` |
| A query's queue doesn't exist | From `QueryAsync`, at once | `PublishReturnException` (a `PublishException` with `IsReturn` set): `312 NO_ROUTE` |
| No answer within `QueryTimeout` | From `QueryAsync` | `QueryTimeoutException`, a `TimeoutException` |
| The answering handler threw, or couldn't read the query | From `QueryAsync` | `QueryFailedException`, with `ErrorType`, `ErrorMessage` and `AnsweredBy` |
| `EnsureCreated()` without the configure permission | At startup | `OperationInterruptedException`: `403 ACCESS_REFUSED` |
