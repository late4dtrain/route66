# Route66 Core

Reference `Late4dTrain.Route66.Core` from a shared contracts library or a project that implements handlers. The application chooses where messages go with [Microsoft DI registration](../Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md). Core targets .NET Standard 2.1.

## Optional publisher capabilities

The [batch contract](../../README.md#immediate-batches) is independent of the single-message transports. Existing custom implementations can continue to support one message at a time. An `IBatchTransport` must preflight all encoded groups, use `BatchDispatch<T>.CreateEnvelopeAsync` for each identity and call `AddEncodedBytes` before any send. Mark every item handed to the broker with `BeginSend`, then call `Confirm` or `Fail` only on a definite response. Leave an uncertain item unresolved and stop. The router returns its status as `Unknown`.

For [publisher limits](../../README.md#publisher-admission), keep one `DestinationGate` per configured destination, enter before serialization and dispose the lease on every path. Report only confirmed success and classified transient dependency failures. Dispose the gate with the owning transport.

## Define a message and its handler

A command asks for one action, an event reports something that happened, and a query requests one result. Keep the wire contracts independent of the handlers so another application can reference them.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Messaging;

public record PlaceOrder(Guid OrderId) : ICommand;

[MessageType("shop.order_placed")]
public record OrderPlaced(Guid OrderId) : IEvent;

public record GetOrderStatus(Guid OrderId) : IQuery<string>;

public sealed class PlaceOrderHandler : ICommandHandler<PlaceOrder>
{
    public Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return context.PublishAsync(new OrderPlaced(context.Message.OrderId), token);
    }
}
```

The handler publishes an event for the same order. The application needs an outgoing event route even when no local handler subscribes. The [registration example](../Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md#wire-an-application) completes this program with a projection and a query handler.

## Dispatch contracts

Inject the smallest router you need from `Late4dTrain.Route66.Abstractions.Routers`. `IRoute66Router` combines all three. The table shows the handler count **where the message is handled**. A broker sender can send to a different application without registering its handler locally.

| Router and operation | Receiving contract | Context | Handler count |
|---|---|---|---|
| `ICommandRouter.SendAsync(command, token)` | `ICommandHandler<TCommand>` | `IMessageContext<TCommand>` | Exactly one |
| `IEventRouter.PublishAsync(evt, token)` | `IEventHandler<TEvent>` | `IMessageContext<TEvent>` | Zero or more |
| `IQueryRouter.QueryAsync<GetOrderStatus, string>(query, token)` | `IQueryHandler<GetOrderStatus, string>` | `IQueryContext<GetOrderStatus>` | Exactly one |

`Route66Router` looks up the generic message type for the chosen operation. Call it with the concrete registered type. A missing route throws `InvalidOperationException`. Commands and events can initiate further commands, events and queries through their context. A query handler reads `context.Query` and its context exposes only further queries.

[Direct](../Late4dTrain.Route66.Direct/README.md) awaits local handlers. Brokered sends and publishes complete at the transport and the remote handler may run later. A brokered query waits for a reply and can surface `QueryTimeoutException` or `QueryFailedException`. See [broker queries](../../README.md#queries-over-brokers) for reply routing and timeouts.

## Scopes and message identity

`HandlerRunner` creates an async DI scope per attempt and disposes it after the handler completes. Event subscribers run sequentially in registration order, sharing the scope and context. A failing subscriber prevents later subscribers from running on that attempt. A nested dispatch gets a new scope.

| Context property | Use |
|---|---|
| `MessageId` | The original message ID remains visible across retries. Different producers may reuse the same ID. |
| `CorrelationId` | Follow the conversation across messages and applications. |
| `CausationId` | Find the parent message that triggered this one. It can be null at the entry point. |

To group several sends, wrap them in `using (MessageScope.BeginConversation(correlationId)) { … }`. Within a handler, outgoing messages normally inherit the correlation ID and use the current message ID as their cause. A saga uses a separate [business key](../Late4dTrain.Route66.Sagas/README.md#registration) to load state across deliveries.

## Event contracts and metadata

A broker subscription can select an [event endpoint](../Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md#named-event-registration). Each accepted name identifies one registered CLR event on that endpoint. The primary name comes from `MessageTypeNames`. For long-lived contracts set a stable `[MessageType("dinner.ready.v2")]` independent of the class name.

```csharp
routes.EventContract<DinnerIsReady>("order-board", c =>
{
    c.StrictIdentity = true;
    c.MediaType("application/json");
    c.Schema("urn:dinner:ready:1");
    c.Schema("urn:dinner:ready:2");
    c.Subject("table");
    c.Extension("tenant", propagate: true);
    c.Extension("region");
    c.Convert("dinner.ready.v1", data =>
    {
        var old = JsonSerializer.Deserialize<ReadyV1>(data.Span)!;
        return JsonSerializer.SerializeToUtf8Bytes(new DinnerIsReady(old.Id, old.Dish));
    });
    c.ValidateData(data => JsonSerializer.Deserialize<JsonElement>(data.Span).TryGetProperty("DinnerId", out _));
    c.Validate(e => e.DinnerId != Guid.Empty && !string.IsNullOrWhiteSpace(e.Dish));
    c.Filter(m => m.Event.Extensions.ContainsKey("tenant"));
});
```

Import `System.Text.Json` for this example. The conversion and validation APIs also accept other serializers. Use `Alias("old-name")` for compatible data. Use `Convert("v0", "dinner.ready.v1", upgrade)` to run a first conversion before the terminal v1 converter. Registration rejects duplicate names, collisions with any current contract, dangling paths and cycles. Keep converters pure and deterministic. Schema identifiers are compared as strings. Route66 never retrieves a schema or loads a CLR type from the message.

Strict identity checks the original producer source and ID before cache or receipt lookup. By default the AMQP reader accepts a native ID and a missing source becomes the empty string. Media type matching ignores parameters. A configured list replaces the serializer's default type check. A schema list requires an exact match. After any positive duplicate probe, pending work can recover without decoding. Fresh work upgrades, checks raw fields, deserializes and validates once outside the write transaction. Retries reuse the materialized object. Invalid data produces a stable rejection without echoing the payload. An optional subject list and metadata predicate can deliberately exclude a delivery. A filtered event creates no receipt and still allows committed duplicate recovery.

Register multiple `Filter`, `ValidateData` or `Validate` checks to require all of them. Each stage runs its checks in registration order and stops at the first false result. Keep these callbacks deterministic. A filter returning false excludes a fresh delivery. A filter throwing an exception rejects fresh work with a fixed reason. Both paths still check for committed duplicates. Cancelling the receiver token interrupts processing.

Use `context is IMessageMetadataContext view` to read `view.Metadata` on Route66 contexts. Its `Source`, `WireType`, `MessageId`, `CorrelationId`, `CausationId` and `Endpoint` describe the original delivery. Direct has no producer source, wire type or endpoint. `Metadata.Event.OccurredAt` is nullable. A missing producer time remains unknown even when the transport records a local receive time in `MessageEnvelope.Time`.

```csharp
using (MessageScope.BeginEvent(new EventMetadata(occurredAt, subject: "table",
    schema: "urn:dinner:ready:2", extensions: new Dictionary<string, string> { ["tenant"] = tenant },
    streamKey: dinnerId.ToString("N"), sequence: version)))
{
    await router.PublishAsync(new DinnerIsReady(dinnerId, dish), token);
}
```

`MessageScope.BeginEvent` adds attributes without starting a conversation. An independent root send uses its own message ID as its correlation ID. For custom transport replay, restore the original IDs and attributes with `MessageMetadata.FromSnapshot` and `MessageScope.BeginSendingAs`. An inner `BeginEvent` can add attributes while preserving the restored identity.

Extension names use 1–20 lower-case ASCII letters or digits. System attributes and endpoint selectors are reserved. Values are strings or their UTF-8 AMQP byte representation. A message permits 16 extension fields, up to 1,024 characters per value and 4,096 UTF-8 bytes across names and values. Subject, schema and stream key limits are 512, 1,024 and 128 UTF-8 bytes respectively. A stream key requires a positive sequence. A child has a fresh ID and names its parent as the cause. Only extensions marked for propagation flow automatically. Explicit child fields win on collision and the combined budget is checked again. Treat received fields as untrusted data.

For ordered projections, lock the application row inside the [enlisted transaction](../Late4dTrain.Route66.Inbox/README.md#apply-versions-in-order). Call `EventOrder.Check(current, incoming)` with the last applied version, starting at zero. Apply and persist the next version when it returns true. False indicates a stale duplicate. A gap throws `DeferDeliveryException` with code `sequence_gap`. Configure durable retry to park the gap after the attempt or age budget expires. Repair the missing predecessor before resuming. Timestamps and broker sessions alone cannot enforce projection ordering across delayed retries.

## Handler recovery

`HandlerRunner` runs one attempt by default. Use [`UseRecoverability`](../../README.md#handler-retries-and-recoverability) for automatic registration, or provide a selector when constructing a runner manually.

```csharp
using Late4dTrain.Route66.Handling;
using Late4dTrain.Route66.Recoverability;

var policy = new RecoverabilityPolicy(new RecoverabilityOptions
{
    MaxRetries = 2,
    ShouldRetry = error => error is TimeoutException
});
var runner = new HandlerRunner(scopeFactory, logger: null, metrics: null,
    policyFor: type => type == typeof(PlaceOrder) ? policy : null);
```

The selector runs once per dispatch on the mapped contract. It can return `null` to take the ordinary path. The policy snapshots its options. Attempts share a message and IDs, and each receives a fresh DI scope and handler span. Scope disposal finishes before the delay. The optional `TimeProvider` controls backoff. Cancellation and `DeadLetterMessageException` bypass retries. A classifier failure logs event 1012 and preserves the handler error.

For a [standalone durable inbox](../Late4dTrain.Route66.Inbox/README.md), the handler uses its scoped database session to commit business writes and an incoming receipt atomically. Route66 resolves event subscribers in the attempt scope before opening the transaction. No ordinary receipt is needed when the list is empty or contains only saga adapters. Local retries get fresh transactions. Sends and publishes are immediate.

For [transactional handler writes](../Late4dTrain.Route66.Outbox/README.md), an enrolled attempt reserves an incoming receipt and buffers sends and publishes. A failed attempt rolls back before backoff starts. After commit, delivery failures stay with the outbox dispatcher. Queries and scheduling remain immediate.

Both kinds of receipt skip handler callbacks after commit. When [sagas share the event](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts), recovery retries pending sends associated with that delivery in saga registration order. It skips lifecycle steps, decorators and key selectors. The saga runner isolates its dispatch from an ordinary outbox even when called through a decorator.

## Schedule and withdraw work

Use the existing command or event route. Pass a `DateTimeOffset` or a non-negative `TimeSpan` to `ScheduleSendAsync` or `SchedulePublishAsync`. The returned `ScheduledMessage` contains `DeliverAt` and an opaque `Id`. A relative delay uses the registered `TimeProvider` or the system clock.

```csharp
var pending = await commands.ScheduleSendAsync(new PlaceOrder(id), TimeSpan.FromMinutes(5), token);
bool withdrawn = await commands.CancelScheduledSendAsync<PlaceOrder>(pending.Id, token);
```

For an event call `CancelScheduledPublishAsync<TEvent>`. Use the original message type and route. Withdrawal is best effort. A false result can mean the transport cannot withdraw the message or it has already been delivered. Check that the work is still needed when handling a reminder. See [transport differences](../../README.md#scheduling).

## Broker pipeline and extensions

1. `MessageEnvelopeFactory` builds a CloudEvents envelope. A `MessageType` attribute supplies a stable name. Otherwise a configured prefix and snake-case name, or the full .NET type name, identifies the contract. See [wire format](../../README.md#message-format-cloudevents).
2. The receiving transport maps the wire name to an allowed type. `ReceivedMessageProcessor` checks the media type, consults an optional `IHandledMessageStore` for commands and events, and calls [`IMessageSerializer`](../Late4dTrain.Route66.Serialization.SystemTextJson/README.md) when the body is needed. Unknown names, incompatible media types and unreadable fresh deliveries cause rejection.
3. `HandlerRunner` selects handlers for the mapped contract, even when deserialization produces a derived instance. The processor rejects a null or incompatible result before calling a handler or remembering the delivery. Ordinary command or event failures reach the receiver for transport-specific settlement. `DeadLetterMessageException` requests permanent rejection. Query results and failures travel in replies. Queries bypass the handled-message cache.

For brokered commands and events, `ReceivedMessageProcessor` identifies a delivery by the producer's CloudEvents `source` and `id`. A missing source counts as an empty string. Deliveries protected by an inbox receipt and outbox events shared by ordinary and saga subscribers bypass cache reads and writes. When only saga adapters handle a contract selected by `UseInbox` or `UseOutbox`, a cache hit suppresses lifecycle steps and allows recovery of pending sends.

After validating the envelope type and content type, the receiver can [recover pending saga sends](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) using the delivery identity alone. This works for saga-only cache hits and for committed receipts on mixed events or decorated saga handlers. On a saga-only cache miss, [`IInboxReceiptLookup`](../Late4dTrain.Route66.Inbox/IInboxStore.cs) or [`IOutboxReceiptLookup`](../Late4dTrain.Route66.Outbox/IOutboxStore.cs) lets the receiver honor a receipt written before the last ordinary subscriber or decorator was removed.

For cached deliveries, a custom [`IHandledMessageStore`](Receiving/IHandledMessageStore.cs) receives an opaque 64-character key derived from this pair in the `messageId` parameter. The handler and logs still see the original ID. See [cache configuration](../Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md#remember-broker-deliveries).

For a new transport implement the relevant `ICommandTransport`, `IEventTransport` or `IQueryTransport` interfaces and register factories through [`Route66Builder`](../Late4dTrain.Route66.Extensions.Microsoft.DependencyInjection/README.md#extend-registration). Command and event transports implement both scheduling and withdrawal. Use the shared processor for incoming broker envelopes and implement settlement in the transport.

For broker queries, call [`PendingQueries.Expect`](Querying/PendingQueries.cs) before sending and dispose the returned waiter when done. Cleanup only removes that waiter's registration. Use a fresh message ID for each query because `TryAnswer` matches replies by causation ID, and a late reply could otherwise reach a newer query.

## Extending execution

A scoped [execution policy](Execution/HandlerExecution.cs) owns one command or one event group. Use `routes.AddExecutionPolicy<MyPolicy>(new[] { typeof(PlaceOrder) })` in `AddRoute66`. An empty array selects all command and event contracts. Overlapping selections fail during registration. The handler runner creates one policy per selected attempt. Unselected deliveries leave its dependencies unresolved.

An owner either invokes `await attempt.InvokeAsync(token)` exactly once and returns `ExecutionOutcome.Handled` after commitment, or proves an earlier commit and returns `ExecutionOutcome.Duplicate`. Release transaction resources before any post-commit dispatch. Exceptions before commitment follow normal recoverability. Only recover committed sends after a commit. `ProbeAsync` must release its resources before deserialization and must never reserve in `PreviousOwnership` mode.

Register independent recovery via `routes.AddDuplicateRecovery<PlaceOrder, MyRecovery>()`. Recovery gets [delivery identity](Messaging/DeliveryIdentity.cs) and operation metadata, with no payload, in registration order. Independent adapters implement `IIndependentHandler`. Inbox and Outbox check historical ownership for independent handlers even without a recovery mapping. A custom policy can opt in with the `AddExecutionPolicy` overload that accepts `probePreviousOwnership`. On broker deliveries this also requests a `BeforeMaterialization` probe for ordinary commands and events. A committed result bypasses decoding. A miss still requires atomic reservation after decoding. Return `ProbeResult.Unsupported` for read-only checks if the only way to prove a commit is to reserve. See [command factories and deferred activation](../Late4dTrain.Route66.Inbox/README.md#selecting-handlers-and-identifying-duplicates).

`DeliveryInfo.Current` follows the execution context of the handler attempt. Use `DeliveryInfo.ForContext(context)` when an awaited worker receives the original message context without that flow. Both provide the original delivery identity and the state shared across sequential retries. Access through the original context ends with its attempt. A new dispatch gets separate state even if its message ID is identical.

The [capture scope](Execution/OutgoingCaptureScope.cs) binds an `IOutgoingMessageCapture` to one router. Use a disposable scope and await each send or publish. Queries, scheduling and withdrawal stay immediate. `Suppress()` temporarily bypasses individual capture and restores it on disposal. A nested delivery can establish its own capture. A suppressed capture still prevents explicit batch dispatch until its outer scope ends. Starting a conversation inside a handler or restored send also preserves the batch restriction.

## Diagnostics and testing

An `IReceiverProbe` exposes local lifecycle state and active callbacks. An optional [`IReceivePathProbe`](Receiving/IReceiverProbe.cs) adds a bounded interruption record. Check for a non-null `ReceivePath` before reading consecutive receive errors and UTC failure or recovery times. Probes never start a receiver. An active processor can still have a failed receive path.

Collect `Route66Telemetry.ActivitySourceName` and `Route66Telemetry.MeterName`, both `Late4dTrain.Route66`. The [telemetry reference](../../README.md#tracing-and-metrics) lists spans and instruments. Use [Core tests](../Late4dTrain.Route66.Core.Tests/README.md) for envelope, identity, routing, logging and metric contracts. For application handlers, the [testing guide](../../README.md#testing-your-handlers) uses a local route and a controllable clock.
