# Route66 sagas

A saga coordinates a process that spans several messages, such as an order that waits for payment before it is confirmed. It keeps state between those messages. Each message it handles is a step: Route66 finds the saga's state by a key taken from the message, runs the step, and saves the state.

| Package | Contains |
|---|---|
| `Late4dTrain.Route66.Sagas` | `ISagaHandler<,>` and the start, continue, end and cancel handler interfaces; `ISagaContext<,>`, `ISagaStateStore`, the engine, and `InMemorySagaStateStore` |
| [`Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection`](../Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md) | `UseSagas`, `Route66SagaOptions` and `SagaRegistration<,>` |
| `Late4dTrain.Route66.Sagas.SqlServer` | `UseSqlServerStore`: saga state in a SQL Server table ([guide](../Late4dTrain.Route66.Sagas.SqlServer/README.md)) |
| `Late4dTrain.Route66.Sagas.PostgreSql` | `UsePostgreSqlStore`: saga state in a PostgreSQL table ([guide](../Late4dTrain.Route66.Sagas.PostgreSql/README.md)) |
| `Late4dTrain.Route66.Sagas.MongoDb` | `UseMongoDbStore`: saga state in a MongoDB collection ([guide](../Late4dTrain.Route66.Sagas.MongoDb/README.md)) |
| `Late4dTrain.Route66.Sagas.AzureTableStorage` | `UseAzureTableStorageStore`: saga state in an Azure Storage table ([guide](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md)) |

Messages, handlers and routing are described in the [main README](../../README.md).

## Quick start

### Finish or cancel from a handler

A checkout starts when the customer places an order. A payment review can leave it pending, approve it or decline it. Use `IContinueSagaHandler` for that decision. Call **`context.Finish()`** on approval and **`context.Cancel()`** on decline. Returning without either call keeps this checkout active.

Run this as `Program.cs` in a .NET 10 console app with implicit usings enabled. [Add references](../../README.md#installing) to [Direct registration](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md), [saga registration](../Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md) and `Microsoft.Extensions.DependencyInjection`. The example runs in memory with no broker or database.

```csharp
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Sagas;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddRoute66(routes =>
{
    routes.UseDirect(direct =>
    {
        direct.Receive<OrderPlaced>();
        direct.Receive<PaymentReviewed>();
        direct.Receive<CheckoutClosed>().WithHandler<PrintOutcome>();
    });

    routes.UseSagas(sagas =>
    {
        sagas.UseInMemoryStore();
        sagas.Add<CheckoutSaga, CheckoutState>()
            .Named("checkout")
            .StartsWith<OrderPlaced>(m => m.OrderId)
            .ContinuesWith<PaymentReviewed>(m => m.OrderId);
    });
});

await using var provider = services.BuildServiceProvider();
var router = provider.GetRequiredService<IEventRouter>();
var store = provider.GetRequiredService<ISagaStateStore>();

foreach (var decision in new[] { Decision.Approved, Decision.Declined })
{
    var id = Guid.NewGuid();
    await router.PublishAsync(new OrderPlaced(id, 42m));
    await router.PublishAsync(new PaymentReviewed(id, Decision.Pending));
    Console.WriteLine(await store.FindAsync("checkout", id.ToString()) is null ? "closed" : "waiting");
    await router.PublishAsync(new PaymentReviewed(id, decision));
    Console.WriteLine(await store.FindAsync("checkout", id.ToString()) is null ? "closed" : "waiting");
}

public enum Decision { Pending, Approved, Declined }
public record OrderPlaced(Guid OrderId, decimal Total) : IEvent;
public record PaymentReviewed(Guid OrderId, Decision Decision) : IEvent;
public record CheckoutClosed(Guid OrderId, decimal Total, string Outcome) : IEvent;

public sealed class CheckoutState
{
    public decimal Total { get; set; }
}

public sealed class CheckoutSaga :
    IStartSagaHandler<CheckoutState, OrderPlaced>,
    IContinueSagaHandler<CheckoutState, PaymentReviewed>
{
    public Task HandleAsync(ISagaContext<CheckoutState, OrderPlaced> context, CancellationToken token)
    {
        if (context.IsNew)
            context.State.Total = context.Message.Total;

        return Task.CompletedTask;
    }

    public async Task HandleAsync(ISagaContext<CheckoutState, PaymentReviewed> context, CancellationToken token)
    {
        var review = context.Message;
        switch (review.Decision)
        {
            case Decision.Approved:
                await context.PublishAsync(new CheckoutClosed(review.OrderId, context.State.Total, "paid"), token);
                context.Finish();
                return;

            case Decision.Declined:
                await context.PublishAsync(new CheckoutClosed(review.OrderId, context.State.Total, "cancelled"), token);
                context.Cancel();
                return;

            default:
                return; // Still waiting for a final decision.
        }
    }
}

public sealed class PrintOutcome : IEventHandler<CheckoutClosed>
{
    public Task HandleAsync(IMessageContext<CheckoutClosed> context, CancellationToken token)
    {
        Console.WriteLine($"{context.Message.Outcome} {context.Message.Total}");
        return Task.CompletedTask;
    }
}
```

Run `dotnet run`. The first checkout prints `waiting`, `paid 42`, `closed`. The second prints `waiting`, `cancelled 42`, `closed`. Each decision uses the total saved by the start handler. A further `PaymentReviewed` for either closed order is ignored. Sending `OrderPlaced` again can start a new checkout.

### Choose the lifecycle role

| What the incoming message means | Interface | Mapping | On a successful return |
|---|---|---|---|
| It can start the workflow | `IStartSagaHandler<TState, TMessage>` | `StartsWith` | Create or update state unless the handler finishes or cancels |
| The next step depends on state | `IContinueSagaHandler<TState, TMessage>` | `ContinuesWith` | Update state unless the handler finishes or cancels |
| It always means success | `IEndSagaHandler<TState, TMessage>` | `EndsWith` | Finish automatically |
| It always means cancellation | `ICancelSagaHandler<TState, TMessage>` | `CancelsWith` | Cancel automatically |

If the payment service emits separate final events, use the [automatic checkout example](../Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/README.md#automatic-completion-and-cancellation). The saga can implement both terminal roles or neither. Only a start message can create missing state.

**An early return still counts as success.** An end or cancel handler cannot veto its mapping by returning early. Use a continuation for a deadline that might be stale, or for two events that can arrive in either order. [TableSaga](../../demo/mixed/Route66.Demo.Mixed.Api/Sagas/TableSaga.cs) waits for both drinks and dinner, then calls `Finish()` from whichever step runs last.

### What a terminal call commits

- `Finish()` and `Cancel()` record a decision for the current attempt. The handler keeps executing until it returns or throws. Repeating the same decision is harmless. Opposite decisions, including a conflict with an automatic role, throw `InvalidOperationException` before saving.
- After a successful handler return, the runner clears live state for either outcome. With no outgoing messages or retention requirements it deletes the existing record, or skips insertion for a new saga. Otherwise `FindAsync` returns a record with `State == null` until pending sends, [completion markers](#durable-deadlines-and-completion-markers) and resume records have cleared.
- `IsFinished` means successful completion. `IsCancelled` means business cancellation. Both start as `false` on each attempt. Automatic roles set their outcome after the handler returns. Neither flag is an audit history. Publish a domain event or keep an application record if the outcome must remain visible.
- Cancelling a `CancellationToken` requests that an operation stop. The runner checks cancellation before persisting the step, even if the handler returns normally. Propagate cancellation to operations inside the handler too. A thrown handler exception discards the attempt's changes and buffered messages. Cancellation after a save cannot roll it back.
- `Cancel()` clears the instance's durable deadlines. It cannot reverse earlier work or withdraw transport schedules. If a refund needs acknowledgement, save a `RefundPending` stage, send a refund command and return. Cancel only once a later message confirms the refund. See [Consistency](#consistency) for immediate operations and retries.

## Steps

A saga implements the lifecycle interface that matches each mapped message: `IStartSagaHandler`, `IContinueSagaHandler`, `IEndSagaHandler` or `ICancelSagaHandler`. Each inherits `ISagaHandler<TState, TMessage>`, which supplies `HandleAsync`. The class doesn't keep anything in fields: Route66 creates it per step, and the state lives on the context. `ISagaContext<TState, TMessage>` is the message context (see [Handlers](../../README.md#handlers)) with:

| Member | What it is |
|---|---|
| `State` | The saga's state, loaded before the step and saved after it. Change it in place. |
| `SagaKey` | The key this saga instance is found by |
| `SetDeadline(name, dueAt, message)`, `CancelDeadline(name)` | Extension methods that change a [durable deadline](#durable-deadlines-and-completion-markers) only if this step commits |
| `IsNew` | `true` when this message started the saga |
| `Finish()` | Request successful completion. The save clears live state and retains any undelivered messages. |
| `Cancel()` | Conditionally cancels a start or continue step; this does not undo earlier work |
| `IsFinished`, `IsCancelled` | Distinct success and cancellation flags for the current attempt |
| `Message`, `MessageId`, `CorrelationId`, `CausationId` | As on any handler's context |
| `SendAsync`, `PublishAsync`, `ScheduleSendAsync`, `QueryAsync`, … | As on any handler's context; see [Consistency](#consistency) for when they happen |

Route66 registers the saga as transient unless it already has a registration. A retry can run the same handler instance again with a fresh context. Keep workflow data in `State` and read the outcome from the current context.

**Await all work before returning from a step.** Do not pass the context or its mutable state to background work. When the awaited handler ends, Route66 closes the context even on failure. Later sends, publications, queries, schedule changes, deadline changes and lifecycle calls throw `InvalidOperationException`. A buffered send racing closure either enters the step's snapshot or fails. An immediate operation already handed to a transport may still complete.

### State

State is stored as JSON, serialized with System.Text.Json's **default** settings. That isn't the serializer you may have chosen for messages, and it can't be configured. `TState` needs a parameterless constructor — the type constraint requires one — and public settable properties.

Plan for records that remain active while the application changes. With the default JSON mapping, the following rules apply.

| Change | What happens to a saga already running |
|---|---|
| An optional property added | If the JSON omits the property, it keeps its initializer or default value, which can be `null` |
| A property removed | Its stored value is dropped at the next save |
| A property renamed | The stored name no longer matches. The new property takes its initializer or default value |
| A property's type changed | Compatible values can still load. An incompatible value causes deserialization to fail before the handler runs |
| An enum's numbers changed | Enums are stored as numbers, so the meaning of stored values changes |

Matching is case-sensitive, and the state is serialized as the declared `TState`, so a derived state's extra properties are never written. Give a long-running saga an explicit `Named(…)` so the class can move without changing the storage key.

### Upgrade stored state

Adding optional properties usually needs no migration. When a property changes meaning or name, register one pure conversion per schema change. This example renames `Items` to `Count` for a state with just that field.

```csharp
sagas.Add<Checkout, OrderState>()
    .Named("checkout")
    .StartsWith<OrderPlaced>(m => m.OrderId)
    .ContinuesWith<Paid>(m => m.OrderId)
    .MigrateState(1, state => JsonSerializer.SerializeToElement(new OrderState
    {
        Count = state.GetProperty("Items").GetInt32()
    }));
```

Use `System.Text.Json` for the JSON operations. Version 1 is the starting schema, including existing state with no version. Each `MigrateState(n, …)` produces version `n + 1`. Register every step in order, starting at 1. Preserve all fields the next version needs. Fresh instances start on the latest registered version.

The runner converts the last committed state before invoking the step. A version conflict restarts from the winning record, so conversions must be deterministic and free of external effects. The new state and schema version commit together with the successful step. A failed conversion, failed callback or newer unsupported schema leaves the original state available for a later attempt. Deploy compatible readers before advancing long-lived instances.

## Registration

`UseSagas` goes inside `AddRoute66`, in any order relative to the transports.

| `Route66SagaOptions` member | What it does |
|---|---|
| `UseInMemoryStore()` | Keeps state in memory: for tests and local development. It is lost when the application stops and isn't shared between instances. |
| `….EnsureCreated()` | On the `SagaStoreBuilder` every store method returns: creates the store's tables or collections at startup. See [Creating the schema](#creating-the-schema). |
| `UseSqlServerStore(connectionString, configure?)`, `UsePostgreSqlStore(…)`, `UseMongoDbStore(…)`, `UseAzureTableStorageStore(…)` | Keeps state in a database; see [Stores](#stores). Each comes from its own package. |
| `UseStore(instance)` | Borrows your `ISagaStateStore`. The caller owns its lifetime. |
| `UseStore<TStore>()`, `UseStore(serviceProvider => new MyStore(...))` | Creates a singleton `ISagaStateStore` owned and disposed by the service provider. |
| `UnsentMessageResendInterval` | The wait between sweeps and the minimum age of pending messages. Defaults to 30 seconds. Registration accepts 1 to 4,294,967,294 milliseconds (about 49.7 days). See [Consistency](#consistency). |
| `HandledMessageIdsToKeep` | Number of recent delivery keys retained per saga. Defaults to 100. See [duplicate delivery](#duplicate-delivery). |
| `Add<TSaga, TState>()` | Registers a saga and returns its `SagaRegistration` |

| `SagaRegistration<TSaga, TState>` member | What it does |
|---|---|
| `StartsWith<TMessage>(message => key)` | `TMessage` begins the saga when none is running for its key, and continues it when one is |
| `ContinuesWith<TMessage>(message => key)` | `TMessage` continues a running saga. If none is running for its key, the message is logged and ignored. |
| `EndsWith<TMessage>(message => key)` | Runs for a running saga, then completes it after the handler returns successfully |
| `CancelsWith<TMessage>(message => key)` | Runs for a running saga, then cancels it after the handler returns successfully |
| `Named(string)` | The saga's name in the store. Set it so that renaming the class doesn't orphan stored sagas. Defaults to the class's full name. |
| `UseKeyFormat(SagaKeyFormat)` | Restrict all lifecycle mappings to one key format, including mappings declared earlier. The default is `SagaKeyFormat.Default`. |

- **Keys** must be present on every message. A mapping that returns `null` throws when the message arrives. Each message type maps to a saga once. See [Choosing a key format](#choosing-a-key-format) before using a timestamp as a key.
- **Requirements:** a saga needs at least one `StartsWith`, and its class must implement exactly the lifecycle interface matching every mapping. It can have more than one `StartsWith`, for a process that any of several messages may begin, whichever arrives first.
- **Conditional outcomes:** start and continue handlers can call `Finish()` or `Cancel()` after checking the message and state. An end or cancel role applies its outcome automatically after the handler succeeds.
- **Unique definitions.** Register each `Add<TSaga, TState>()` pair once. Each saga must have a distinct final storage name across all `UseSagas` calls in the service collection. A second registration of the same pair fails even if you give it a different name.
- **Messages and handlers:** a saga can handle commands and events, but not queries. It handles them as their ordinary handler, so a command a saga maps can't also have an `ICommandHandler`. An event can still have other handlers, including other sagas.
- **Routes:** the saga runs for its messages however they arrive, through Direct or received from a broker. They still need routes.

### Choosing a key format

Prefer a stable business ID or GUID common to every step. `SagaKeyFormat.Default` preserves strings exactly, including case and trailing spaces. It formats numbers and other `IFormattable` identifiers with the invariant culture. For custom keys, return a stable string from the mapping or supply a stable `ToString()` implementation.

Timestamp keys preserve all seven fractional digits automatically. The default chooses the format below from the input type. Keep that type consistent across starts, continuations, completions and cancellations. A UTC `DateTime` and a `DateTimeOffset` use distinct prefixes even for the same instant.

To enforce a single timestamp type, call `UseKeyFormat`. In this example both messages must carry a UTC `DateTime` named `WindowStart`.

```csharp
sagas.Add<WindowSaga, WindowState>()
    .Named("meter-readings")
    .UseKeyFormat(SagaKeyFormat.UtcDateTime)
    .StartsWith<WindowOpened>(m => m.WindowStart)
    .EndsWith<WindowClosed>(m => m.WindowStart);
```

| Format | Input | Example stored value |
|---|---|---|
| `UtcDateTime` | A UTC `DateTime`. Local and unspecified values are rejected. | `utc1:2026-12-17T08:15:45.1000001Z` |
| `DateTimeOffsetInstant` | A `DateTimeOffset` normalised to UTC. Different offsets for the same instant share a key. | `instant1:2026-12-17T08:15:45.1000001Z` |

An invalid timestamp or a key of the wrong type for an explicit format raises `InvalidOperationException` before loading state. For a store lookup, compute the text with `SagaKeyFormat.Default.Format(timestamp)`. Check that each producer and serializer preserves the timestamp precision and UTC designation.

## How a step runs

1. **Find the saga and check its history.** The runner looks up the saga by name and key and remembers whether it already handled this delivery. Broker delivery keys include the producer’s source.
2. **Send pending messages.** The runner retries pending deliveries before running a new step. If a Direct handler calls back into the same saga during delivery, the outer sender retains the batch. The runner skips an already handled message even if sending the final event just deleted the record.
3. **Missing state.** A `StartsWith` message can begin a saga. The runner logs and ignores continuation, end and cancel messages for missing keys by default.
4. The step runs.
5. **Save.** The store writes state, pending messages and recent delivery keys together. `EndsWith`, `CancelsWith`, `Finish()` and `Cancel()` all clear live state. A saga that starts and ends in a single step with no pending messages or retained marker needs no record.
6. **Send and checkpoint.** Each success removes only the confirmed head. Terminal records are deleted after pending sends, completion markers and audit records clear.

## Consistency

**Concurrent messages.** Two messages for the same saga can be handled at once, by parallel consumers or several instances. Every save is conditional on the version the step loaded. If another message saved first, the save fails with `SagaConflictException`, and the step runs again on the newer state. The same happens when two starting messages race: the second runs again as a continuation of the saga the first one created.

The runner retries a conflicting save or delete if the attempt number is below five. Draining earlier pending messages also advances that counter. An exhausted `SagaConflictException` reaches the Direct caller or the broker receiver.

Each new saga gets an instance ID that survives state updates and eviction of older delivery keys. When a retry finds that the original instance disappeared or another instance replaced it, the runner skips the stale step and logs `SagaInstanceChanged` (5008). A start that initially lost an insert race can still join the winning instance. For messages first arriving after key reuse, include a workflow run ID in the correlation key or check it in the handler.

**Messages are stored with the state (a transactional outbox).** Commands and events a step sends or publishes aren't sent at once. They are stored in the same write as the saga's state, so the state can't move on without its messages, and no message goes out for a state that wasn't saved. If the save loses a race, they are dropped, because the step runs again. Each one gets its message ID, correlation ID and causation ID when the step sends it, and keeps them however many times it is sent.

**Before the save.** Await each `SendAsync` and `PublishAsync` on the saga context. Each call checks its own cancellation token and the outgoing route before buffering. An already cancelled token raises `OperationCanceledException`. A missing command or event route raises `InvalidOperationException`. If the exception escapes the step, Route66 discards the attempt's state changes and all its buffered messages. Cancelling a separate token after the call completes does not withdraw a buffered message.

The saga runner suspends any [ordinary handler outbox](../Late4dTrain.Route66.Outbox/README.md) while handling a command or event, including when a decorator calls the saga adapter. A later failure in the decorator or another subscriber can roll back the ordinary transaction. The saga keeps its own saved state and any messages still awaiting delivery.

**Sending after the save.** A delivery failure normally logs a warning and leaves the messages in the store. The next dispatch for that key tries to send them before running another step. The resender can also recover them. If cancellation interrupts delivery after the save, the exception can reach the caller and the saved changes remain in place.

**Direct calls back into the same saga.** A Direct command or event can reach the same saga key while its saved batch is going out. That step runs inline and saves its changes with any new messages appended to the batch. Route66 finishes the original batch before sending the new messages. A failed send leaves the failed message and its unsent tail available for retry with their original IDs.

**The resender.** A hosted service started by `UseSagas` looks for sagas whose messages have been unsent for longer than `UnsentMessageResendInterval`, and sends them. That covers a failed send and an application that stopped between saving and sending. Run the application on the .NET Generic Host or ASP.NET Core for it to run.

- The resender waits one interval before the first sweep and again after each sweep. Each sweep processes up to 100 sagas.
- The built-in providers advance by key within each saga name. They retain the age cutoff for that pass and rotate names after each page. Foreign, unreadable, quarantined and deferred records consume scan capacity but do not prevent the next sweep from reaching later keys. A version change between the page and the point read skips the candidate. Inserts behind the cursor become visible on the next pass.
- The resender calculates the cutoff from the application’s `TimeProvider`. SQL Server, PostgreSQL and Azure Tables stamp changes using the service clock. MongoDB and the in-memory store use the writing host’s clock. Keep those clocks aligned to avoid premature or late retries.

**At least once.** A message can go out more than once, for example when the resender and the saga's next step send the same leftover messages at the same time. It always goes out under the same message ID, so a receiver can recognise the repeat. (Clearing the messages after they're sent is itself conditional, and a lost race there is ignored rather than retried — which is exactly the case that sends them twice.)

### Bounded scans and inspection

Set `ReadLimits` in `UseSagas` to override the defaults shown below. Use one policy across registrations. Each resend sweep, maintenance sweep, pending-send inspection and timer inspection has a separate budget.

```csharp
sagas.ReadLimits = new SagaReadLimits(
    pageSize: 100,
    maxPages: 8,
    maxRecords: 256,
    timeout: TimeSpan.FromSeconds(30));
```

- `pageSize` accepts 1–100 candidate keys per physical page. `maxPages` accepts 1–100 page reads, including empty pages. `maxRecords` accepts 1–10,000 candidates, including discarded rows. Each candidate needs at most one full record read for inspection. Smaller requested result pages reduce the key fetch size. A continuation within one key's timers also counts as a record read.
- `timeout` accepts 1 millisecond through 1 hour. The elapsed-time budget controls admission to reads and limits the wait for a stalled provider. A timed-out read throws `TimeoutException`. The worker never processes its late result. Custom stores must honour cancellation and set finite driver timeouts. A read that ignores cancellation can still hold resources after its caller returns. The budget cannot interrupt an already admitted send, callback or conditional write. Those use their own cancellation contracts.
- When a scan runs out of capacity, a result page can be short or empty. Continue until `AfterKey` is null. Pass the value unchanged. The opaque token is scoped to the current registration, saga name, kind of listing and quarantine filter. Restart from the beginning if the application restarts, the token is over ten minutes old or more than 1,024 continuations have displaced it. Pages reflect current records, so recheck the revision and instance before any repair.
- Each worker examines at most 100 actionable rows across registered names per sweep. Manual draining ignores age but retains an independent cursor. A restart starts a new pass. Delivery remains at least once. Providers can examine more index entries than the returned key count when matching sparse work.

For cross-key timer inspection use `ListDeadlinePageAsync("checkout", afterKey, pageSize: 25, quarantinedOnly: true, token: token)`. A pending send suppresses automatic timer execution but does not hide timer metadata from inspection. The page omits state and message bodies. For one known instance use [the deadline procedure](#recover-a-failed-deadline).

### Upgrade saved messages and deadlines

New saga sends and deadlines store the wire name in a versioned record. Give contracts a stable `[MessageType("shop.order.opened.v1")]` to allow a CLR class rename. The replay worker resolves only registered routes and mapped continuations. The built-in router supplies the route catalogue. Custom routers used for buffering or replay must implement `IOutgoingRouteCatalog` and list their registered command and event types.

Even with Direct, each buffered send must identify one outgoing route of its kind. A deadline must identify one continuation of its kind on that saga. The step rejects an ambiguous name before saving. Workers skip unreadable batches, including future record formats, without changing their revision or counting them against the resend limit.

When withdrawing an old wire name, register a mapping under `UseSagas`. The example assumes a matching outgoing event route and command route.

```csharp
sagas.MapSavedEvent<OrderOpened>("shop.order.created.v1",
    data => new OrderOpened(data.GetProperty("Order").GetGuid()));
sagas.MapLegacyCommand<ReserveStock>("Shop.Reserve, Shop.Commands");
```

`MapSavedEvent` and `MapSavedCommand` accept a prior wire name. `MapLegacyEvent` and `MapLegacyCommand` accept a prior CLR full name and assembly name from an unversioned snapshot. A legacy name that still matches a registered type can replay directly. Closed generic arguments retain their assembly name, culture and public key token, with version-only changes accepted. No assembly is loaded from the saved name.

The optional converter receives a `JsonElement` and must return the registered replacement. Compatible payloads can use the default deserializer. The names are specific to the operation and record format. Inbound aliases and ordinary outbox mappings have their own configuration. A missing route or conversion failure leaves a saved send pending for repair and quarantines an affected deadline. Workers report unknown future formats and leave them untouched. Keep mappings available through the last pending send and deadline, including terminal instances.

Message and correlation IDs must be present. Causation can be absent. Use nonblank IDs without control characters or unpaired UTF-16 surrogates. An invalid ambient identity causes `InvalidOperationException` before Direct routing. The runner also validates identity before storing messages or timers so a rejected step leaves the previous history readable.

Route66 reports exceptions from explicit saved-message and state converters as a `JsonException` with a fixed message. This keeps the saved payload out of worker logs. Worker cancellation interrupts the upgrade and leaves the saved data available for another attempt.

The saved identity, correlation, causation and supplied event attributes survive replay. A legacy record without a recorded occurrence has an unknown occurrence time. A deadline's due time is only its execution threshold.

**If the handler throws**, the runner leaves this attempt’s state changes, buffered messages and incoming message ID unsaved. Direct propagates the exception. A broker receiver applies its own retry and settlement rules. External side effects performed by the handler may already have happened.

### Handler retries

[Recoverability policies](../../README.md#handler-retries-and-recoverability) apply to saga adapters like other handlers. If a step throws before saving, another local attempt uses fresh DI dependencies, reloads stored state and discards the failed attempt’s buffered messages. A retry that already observed a live instance cannot update or cancel a replacement under the same key. If a later event subscriber fails, a saga step already completed in this dispatch is skipped, even after terminal record deletion.

These safeguards span one local dispatch. A new broker delivery relies on the persisted history still available for its key. Saga conflict retries and outbox resends keep their own rules. External effects, including scheduling and queries, can repeat.

### Quarantine and resume

Every successful send advances one saved message under the observed record version. If B in an A, B, C batch fails, the checkpoint for A survives a restart. B retries with its original ID, then C can run. A crash between confirmation and the checkpoint can still repeat A. A Direct callback can append messages or finish the saga. The sender reloads and checks ownership, instance, input receipt and head ID before removing that single message.

Use the code-only `SendRetryPolicy` in `UseSagas` for a bounded send budget.

```csharp
sagas.SendRetryPolicy = new SagaSendRetryPolicy(
    maxAttempts: 5, retryDelay: TimeSpan.FromMinutes(5), maxAge: TimeSpan.FromHours(1));
```

Without this policy a failed send remains available for the next dispatch or hosted sweep. With the policy, each failed head records its first failure, attempts and next retry. The original attempt counts toward the limit. When the next retry would be outside the age budget or the attempt limit is reached, the head enters quarantine. An overdue retry whose age budget elapsed also enters quarantine. A new step for that key receives `SagaSendBlockedException` while delivery waits or is quarantined. A duplicate can retry only an eligible matching prefix. Other keys continue to make progress.

Resolve `SagaRecoveryOperations` from the owning application. Authenticate and authorise the operator before exposing these methods. Use `ListAsync("checkout", afterKey, pageSize, token)` with pages of 1 to 100 items. Follow the [opaque cursor and budget rules](#bounded-scans-and-inspection). The summaries omit bodies and state. Check the current revision with `PreviewAsync` before resuming. Acceptance makes the saved head eligible for delivery. Use the same request after an uncertain response, verify `AuditAsync`, and monitor dispatch separately. Keep this local procedure behind application authorisation. The pending-send resume API stores the operation and reason but does not authenticate or persist an operator identity.

```csharp
var head = await operations.PreviewAsync("checkout", orderKey, token);
if (head is { Quarantined: true })
{
    // First reconcile downstream effects and repair the route or dependency.
    var result = await operations.ResumeAsync(
        "checkout", orderKey, head.Revision, operationId, "Projection available", token);
    await operations.DrainAsync(token);
}
```

Use one stable operation ID per decision and keep the same revision and reason for retries. The conditional update resets the attempt budget and preserves all original IDs. A concurrent change raises `SagaConflictException`. Inspect the current head before deciding whether to retry. A repeated request returns the prior result, including the previous attempt count. `AuditAsync` reads those records. Keep reasons free of secrets. Resume records become eligible for cleanup seven days after resume. Cleanup waits until pending sends clear. A manual drain can also advance other ready work for this owner, including deadlines.

### Durable deadlines and completion markers

Configure workflow behaviour per registration. This example assumes the checkout implements the corresponding saga lifecycle interfaces.

```csharp
sagas.Add<Checkout, CheckoutState>()
    .Named("checkout")
    .WhenMissing(SagaMissingState.Defer)
    .RetainCompletion(TimeSpan.FromDays(7), allowKeyReuse: true)
    .StartsWith<OrderPlaced>(m => m.OrderId)
    .ContinuesWith<PaymentReceived>(m => m.OrderId)
    .ContinuesWith<PaymentExpired>(m => m.OrderId);
```

The default `Skip` logs and ignores a non-start message with no live state. `Reject` throws `DeadLetterMessageException`. `Defer` requires a broker endpoint configured for durable retries and uses its retry budget. A Direct delivery or a broker delivery without a retry destination raises `InvalidOperationException` if deferral is needed. Deferral happens before an ordinary receipt commits. On a shared event, other callbacks can run again. Make any effects outside the transaction idempotent.

A completion marker retains an instance ID, the original start receipt and recent delivery keys. Pending terminal sends take priority over expiry. By default the key stays reserved until expiry. With `allowKeyReuse: true` a distinct start can open a new instance while the marker still suppresses a previous delivery. Use a business run ID in the key when different runs may receive indistinguishable messages.

Inside a step, use `context.SetDeadline("payment", dueAt, new PaymentExpired(orderId))`. The continuation must already be registered on the same saga and select the same key. Reusing the name replaces its generation. Use `context.CancelDeadline("payment")` to remove it. All deadline changes commit with the state and buffered sends. Finishing or cancelling clears the instance's deadlines.

The hosted worker checks up to 100 due records across saga names per sweep. Pending sends take priority. The worker claims one eligible deadline per record and invokes that continuation in a fresh scope. Other subscribers receive no message. A live lease holds back other timers and maintenance writes on the same key until the callback saves its result or the lease expires. Other keys remain eligible.

The worker renews the lease every third of its duration, stops renewal before saving and uses the last successful revision. A competing business update, replacement or expired lease invalidates the result. The execution timeout signals cancellation and prevents a late handler from committing. It cannot stop arbitrary user code. Keep external effects idempotent and use the same clock basis on all replicas.

#### Recover a failed deadline

Each generation has its own budget. These defaults apply even when outgoing send retries are unbounded. Override them in `UseSagas` in code.

```csharp
sagas.DeadlinePolicy = new SagaDeadlinePolicy(
    maxAttempts: 5,
    retryDelay: TimeSpan.FromMinutes(1),
    maxAge: TimeSpan.FromDays(1),
    leaseDuration: TimeSpan.FromMinutes(2),
    executionTimeout: TimeSpan.FromMinutes(10));
```

A claim counts as an attempt, including when the worker crashes. An abandoned claim becomes eligible when the lease expires. Handler failures and timeouts delay retries. The retry age starts at the first failure. Reaching the attempt limit or exhausting the retry window quarantines the timer. A missing mapping or incompatible conversion quarantines it immediately. Other eligible deadlines can proceed on the next sweep. Workflows that require strict ordering should gate later steps on persisted business state.

Warning 5014 identifies the affected saga, key, timer and reason code. Inspect the timer, repair the mapping or handler and authorise the operator before resuming. This example assumes an authenticated `operatorId` and a stable `operationId` for the decision.

```csharp
var page = await operations.ListDeadlinesAsync("checkout", orderKey, token: token);
var timer = page.Single(t => t.Name == "payment" && t.Quarantined);
var decision = await operations.ResumeDeadlineAsync(
    "checkout", orderKey, timer.InstanceId, timer.Name, timer.Generation, timer.Revision!,
    operationId, operatorId, "Restored payment event mapping", token);
```

`ListDeadlinesAsync` returns metadata in ordinal name order. Pass the last name as `afterName` for the next page. `DeadlineAuditAsync` returns the newest decisions first. Both default to 50 results and allow up to 100. Keep the actor, operation ID and reason free of secrets and within 128 printable characters each.

Resume resets the budget and keeps the timer's original message ID. A subsequent sweep executes the continuation. A changed generation, instance or quarantine revision invalidates the request. Repeat the exact request to recover the persisted decision after an uncertain response. The same operation ID cannot identify a different decision on this key. Decisions become eligible for cleanup after seven days, once pending sends clear. Neither replaying a decision nor resuming an old generation can reopen a closed workflow.

### Timeouts and stale reminders

Transport scheduling, withdrawals and queries happen immediately. A retried handler may schedule the same reminder twice. Give a deadline its own identity and save that identity in state. A replacement deadline should use a new identity. The [Direct dinner saga](../../demo/direct/Route66.Demo.Direct/Sagas/DinnerSaga.cs) also saves the scheduler's ID to withdraw a reminder.

For example, extend a checkout with a nullable `Guid? ActiveDeadlineId` in its state. On a new order, set it to a fresh GUID and use `context.ScheduleSendAsync(new PaymentDeadlinePassed(orderId, deadlineId), TimeSpan.FromMinutes(30), token)`. Add `direct.ScheduleSend<PaymentDeadlinePassed>()`, implement `IContinueSagaHandler<CheckoutState, PaymentDeadlinePassed>` and map `.ContinuesWith<PaymentDeadlinePassed>(m => m.OrderId)`. Clear or replace the active deadline when payment is extended.

```csharp
// Command contract
public record PaymentDeadlinePassed(Guid OrderId, Guid DeadlineId) : ICommand;
```

```csharp
// Inside CheckoutSaga
public async Task HandleAsync(ISagaContext<CheckoutState, PaymentDeadlinePassed> context, CancellationToken token)
{
    if (context.Message.DeadlineId != context.State.ActiveDeadlineId)
        return; // An old timer fired after the deadline changed.

    await context.PublishAsync(
        new CheckoutClosed(context.Message.OrderId, context.State.Total, "expired"), token);
    context.Cancel();
}
```

Use `CancelScheduledSendAsync<PaymentDeadlinePassed>(scheduled.Id, token)` to attempt withdrawal if the transport supports it. The scheduled message ID identifies a scheduled delivery. The deadline ID identifies the business decision and protects against an old delivery even after a new saga starts under the same order ID.

### Outbox ownership and recovery

Set a stable [`Source`](../../README.md#setting-the-source) for each application. All replicas sharing saga work need the same source, saga names and outgoing routes. The default source is the entry assembly name. A background sweep only considers registered saga names, then checks the owning source before sending. A handler that encounters another source's record for the same name and key fails before changing that record. Keep storage names unique across independent applications or provision separate stores.

The engine stores the instance ID, owning source and a nonempty list of recent delivery keys together in the `HandledMessageIds` JSON field. Keep the source stable while sagas are active or have pending messages. Changing it can prevent the application from finding work it owns.

Each pending message in `UnsentMessages` must preserve the original delivery identity as `InputReceipt`. Duplicate recovery checks the owner and the first receipt before retrying a send. The engine checks the entire batch for missing identities, contract names, operations or payloads before replay. An incomplete history or envelope leaves the batch pending. Inspect the stored record and resender logs if a batch stays pending. Keep the hosted resender running for inputs that never arrive again.

### Duplicate delivery

Each saga remembers the last `HandledMessageIdsToKeep` deliveries in the same write as its state. History and pending messages use the same opaque receipt key. Direct keys derive from the message ID. Broker keys derive from CloudEvents `source` and `id` together, so different producers can reuse an ID. The two kinds of key remain distinct even if a Direct caller uses a broker cache key as its message ID. Handlers and logs still see the original ID.

Duplicate detection has several limits.

- **Ordinary receipts and broker cache entries** provide [separate protection](../../README.md#messages-delivered-more-than-once). A matching committed receipt or cache hit prevents another lifecycle step.
- **After a saga ends or is cancelled**, its record retains the history until pending messages are sent. Deletion removes that history. Without a matching receipt or cache entry, a later duplicate start can create a new saga. Use [completion markers](#durable-deadlines-and-completion-markers) to extend protection after the final send.
- **An older message** can run again once it falls outside the saga's retained history and any separate duplicate protection. While any of its outgoing messages remain pending, their stored input receipt still protects the step against redelivery.
- **Different IDs:** two separate sends of an equal message are two messages, and both run.

### Shared events and ordinary receipts

An event can reach both ordinary subscribers and saga adapters. On the first attempt, they run in registration order. A saga commits its state and pending messages independently of the ordinary subscribers' [inbox](../Late4dTrain.Route66.Inbox/README.md#transaction-boundary-and-retries) or [outbox](../Late4dTrain.Route66.Outbox/README.md#transaction-boundary).

On redelivery, a committed ordinary receipt allows **recovery only**. Route66 skips subscriber callbacks, decorators, saga key selectors and lifecycle steps. It checks sagas in registration order. For each pending batch, recovery sends and clears consecutive messages from the front that belong to this delivery. It stops at the first different input, leaving the rest pending in their original order. A duplicate cancellation cannot delete a replacement saga at the same key. A duplicate start cannot recreate a deleted saga while the receipt still exists.

For example, an order projection commits and a saga's final notification fails. Redelivery retries that notification with its original outgoing ID without updating the projection again. If recovery finishes the terminal saga's pending work, Route66 can delete its record. A further duplicate has no pending work to recover.

The receiver checks the envelope type and content type, then uses the committed receipt to recover saved sends even if the current serializer can no longer read the original body. A fresh delivery with an unreadable body is rejected and leaves its ID available for retry.

For a mixed event or decorated saga command, the broker receiver checks for a committed receipt before reading the body. On a miss it releases the store connection, deserializes, then reserves the delivery atomically. This lets a custom serializer use the same connection pool. If another replica commits during deserialization, its receipt wins and the receiver runs recovery only.

**Decorators.** Forward the original message ID when wrapping the public context. If an awaited worker suppresses `ExecutionContext` flow, pass the original context object to the adapter. This preserves the step’s retry state even after a terminal record has been deleted. The saga runner retains the producer identity and retry state and isolates its sends from the ordinary outbox. If the decorator normalizes an order key, [recovery](SagaMessageRecovery.cs) can find the saved sends for the step that actually ran. If the decorator ignored an invalid message, redelivery has no saved sends to recover and never evaluates the missing key.

**Broker cache.** For contracts selected by `UseInbox` or `UseOutbox`, Route66 distinguishes the handlers it resolves. Events shared by ordinary and saga subscribers bypass the [handled-message cache](../../README.md#messages-delivered-more-than-once). A command or event handled only by saga adapters keeps the configured cache and creates no ordinary receipt. A hit permits only recovery of pending sends for that delivery.

**Changing subscribers.** An application can commit a receipt while a command decorator or ordinary event subscriber is present. If a later deployment removes it, the old receipt still protects the saga. After a cache miss, or when no cache is configured, the built-in inbox and outbox stores check the original source and delivery ID without reserving a new receipt. A match permits recovery only. The outbox can also retry a due ordinary batch. Keep the store, `Source` and receipt selection stable through the redelivery window. A failed lookup fails the attempt before the lifecycle step.

Custom inbox and outbox stores can implement [`IInboxReceiptLookup`](../Late4dTrain.Route66.Inbox/IInboxStore.cs) or [`IOutboxReceiptLookup`](../Late4dTrain.Route66.Outbox/IOutboxStore.cs) for a read-only check. Without it, the receiver checks a mixed or decorated delivery with `BeginAsync` and disposes any fresh reservation without committing before it reads the body. The store must support rollback on disposal and a second reservation of the same ID. Saga-only handlers never make this reservation and rely on the cache and saga history instead. A deleted saga has no history, so account for older deliveries before removing the last ordinary handler.

## Stores

Select exactly one store across all `UseSagas` calls in the service collection. Additional calls can contribute mappings. Conflicting history sizes, resend intervals and repeated store choices fail at registration. Pick the store that matches the database the application already uses. It holds every saga, whichever transport delivers its messages.

**For large sagas, prefer SQL Server, PostgreSQL or MongoDB.** We don’t recommend [Azure Table Storage](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md#limits) when state, pending messages or delivery history can grow large. Each has a separate size limit, and larger pending batches can slow duplicate recovery.

| Store | Where | Version checked on every change | What `EnsureCreated()` creates |
|---|---|---|---|
| `UseInMemoryStore()` | Memory | A counter | Nothing; there is nothing to create |
| `UseSqlServerStore(connectionString)` | Table `[dbo].[Route66Sagas]` | A `BIGINT` counter | The schema if it isn't `dbo` and is missing, the table, and its filtered index |
| `UsePostgreSqlStore(connectionString)` | Table `"public"."route66_sagas"`, state as `jsonb` | A `bigint` counter | The schema if missing, the table, and its partial index |
| `UseMongoDbStore(connectionString)` | Collection `route66_sagas` in database `route66` | A `version` field | The collection and a partial index on `updatedAt` for the resender. The built-in `_id` index keeps the saga name and key pair unique. |
| `UseAzureTableStorageStore(connectionString)` | Table `Route66Sagas`: saga name as partition key, saga key as row key | The entity's ETag | The table |

### Creating the schema

Each `Use…Store` returns a `SagaStoreBuilder`. With the .NET Generic Host, call `EnsureCreated()` on the builder for automatic setup at startup.

```csharp
sagas.UseSqlServerStore(connectionString).EnsureCreated();
```

- **Startup order.** Route66 registers the schema service ahead of its receiving services. Keep hosted service startup sequential if the receivers depend on this order.
- **Repeated setup.** The store creates missing objects and leaves existing data in place. Ensure that any objects you provisioned separately have the expected names and definitions.
- **Permissions.** Automatic setup requires permission to create the store's schema objects. To provision them separately, omit `EnsureCreated()` and create the objects before dispatch. `SqlServerSagaStateStore.GetCreateTableScript(options)` and `PostgreSqlSagaStateStore.GetCreateTableScript(options)` return the same idempotent scripts used during automatic setup.
- **Console apps and tests without a host.** In the [quick start](#quick-start), add `await provider.EnsureSagaStoreCreatedAsync();` immediately after `services.BuildServiceProvider()` when using a durable store that needs setup. Building the provider alone does not start the background resender.
- **Custom stores.** Implement `ISagaStoreSchema` to support automatic setup. Calling `EnsureCreated()` for a store that lacks this interface fails at startup.

### Options

Each durable `Use…Store` takes an optional `configure` callback. This example selects a custom SQL Server schema and table.

```csharp
sagas.UseSqlServerStore(connectionString, sqlServer =>
{
    sqlServer.Schema = "messaging";
    sqlServer.TableName = "Sagas";
});
```

| Options | Members |
|---|---|
| `SqlServerSagaStoreOptions` | `ConnectionString`, `Schema` (`dbo`), `TableName` (`Route66Sagas`), `EnsureCreated` (`false`) |
| `PostgreSqlSagaStoreOptions` | `ConnectionString`, `Schema` (`public`), `TableName` (`route66_sagas`), `EnsureCreated` (`false`) |
| `MongoDbSagaStoreOptions` | `ConnectionString`, `DatabaseName` (`route66`), `CollectionName` (`route66_sagas`), `EnsureCreated` (`false`) |
| `AzureTableSagaStoreOptions` | `ConnectionString`, `TableName` (`Route66Sagas`), `EnsureCreated` (`false`) |

With the default options, `GetCreateTableScript` and `EnsureCreated()` produce the following SQL Server table and index. The [binary primary key](../Late4dTrain.Route66.Sagas.SqlServer/README.md#exact-keys) preserves case and trailing spaces even under a case-insensitive collation.

```sql
CREATE TABLE [dbo].[Route66Sagas] (
    [SagaNameBytes] VARBINARY(400) NOT NULL,
    [SagaKeyBytes] VARBINARY(500) NOT NULL,
    [SagaName] AS CONVERT(NVARCHAR(200), [SagaNameBytes]),
    [SagaKey] AS CONVERT(NVARCHAR(250), [SagaKeyBytes]),
    [State] NVARCHAR(MAX) NULL,
    [UnsentMessages] NVARCHAR(MAX) NULL,
    [HandledMessageIds] NVARCHAR(MAX) NULL,
    [Version] BIGINT NOT NULL,
    [CreatedAt] DATETIME2 NOT NULL,
    [UpdatedAt] DATETIME2 NOT NULL,
    CONSTRAINT [PK_Route66Sagas] PRIMARY KEY ([SagaNameBytes], [SagaKeyBytes])
);
CREATE INDEX [IX_Route66Sagas_Unsent] ON [dbo].[Route66Sagas] ([UpdatedAt]) WHERE [UnsentMessages] IS NOT NULL;
```

### Limits

Each store's guide covers its limits in detail. In short:

| Store | Saga name | Saga key | State | Other |
|---|---|---|---|---|
| [In-memory](#registration) | Any | Any | Any | Lost when the application stops; not shared between instances |
| [SQL Server](../Late4dTrain.Route66.Sagas.SqlServer/README.md#limits) | 200 UTF-16 code units | 250 UTF-16 code units | 2 GB (`NVARCHAR(MAX)`) | The combined primary key fits within SQL Server's 900-byte limit. Longer names or keys throw `InvalidOperationException`. |
| [PostgreSQL](../Late4dTrain.Route66.Sagas.PostgreSql/README.md#limits) | 200 characters | 250 characters | About 255 MB (`jsonb`) | `jsonb` reformats the JSON text; the values are unchanged |
| [MongoDB](../Late4dTrain.Route66.Sagas.MongoDb/README.md#limits) | Any | Any | 16 MB per document | State is stored as JSON text, so it can't be queried field by field |
| [Azure Table Storage](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md#limits) | About 1 KiB, escaped | About 1 KiB, escaped | 32,768 characters, and the same again for a step's unsent messages and for the handled message IDs | Larger states throw `InvalidOperationException` before anything is sent; names and keys are URI-escaped |

A saga's state should stay small anyway: it is read and written on every step. Keep references to large data, not the data itself.

SQL Server and PostgreSQL accept connection strings, typed factories, or factories taking `IServiceProvider`. Each operation owns and disposes its connection. Return a fresh connection every time. With `UseMongoDbStore(database)`, the caller owns the supplied `IMongoDatabase` and its client. For a MongoDB connection string the provider owns one client. Azure Tables uses one `TableClient`. For driver dependencies see the [package list](../../README.md#installing).

### Writing a store

`ISagaStateStore` keeps each saga's `SagaRecord` under its name and key, with an opaque version token. The store writes the state, pending messages and delivery history together. Preserve the engine's complete `HandledMessageIds` JSON object, including the owner, instance ID and delivery keys, even when the state is null. Preserve `InputReceipt` on every pending message.

| Method | Must |
|---|---|
| `FindAsync(name, key)` | Return the record and its version, or `null` |
| `InsertAsync(name, key, record)` | Throw `SagaConflictException` if the saga already exists; return the new version |
| `UpdateAsync(name, key, record, version)` | Throw `SagaConflictException` unless the stored version is still `version`; store the record and return a new version |
| `DeleteAsync(name, key, version)` | Throw `SagaConflictException` unless the stored version is still `version` |
| `FindWithUnsentMessagesAsync(changedBefore, maxCount)` | Return up to `maxCount` sagas that have unsent messages and were last changed before `changedBefore`, for the resender |

Providers can use `SagaVersion.NewCounter()` for an initial 64-bit counter. Treat versions as opaque. After deleting a saga and creating another with the same name and key, an update or delete using the deleted saga's version must fail. The in-memory store uses one counter across all keys. SQL Server, PostgreSQL and MongoDB start each new counter at a random 62-bit offset. Azure Table Storage uses its own ETag.

A store may reformat JSON if the values read back the same. Deleting an already removed record is a conflict. A record with null state and pending messages must remain discoverable by `FindWithUnsentMessagesAsync`. Refresh the modification time on every successful write, even if the contents are unchanged, so the resender can defer failed deliveries.

For deadlines, completion markers and recovery inspection, implement [`ISagaMaintenanceQuery`](ISagaMaintenanceQuery.cs). Store `SagaRecord.MaintenanceAt` as UTC with tick precision in the same conditional write, and return it from `FindAsync`. Page by exact name and an exclusive key in a stable provider order. A null cutoff lists records with pending messages. A non-null cutoff selects records whose maintenance timestamp has arrived. A terminal record with a non-null maintenance time must survive until its cleanup write.

A record with only quarantined timers uses `DateTimeOffset.MaxValue` so that work probes still see it. Eligible timers, leases, marker expiry and audit cleanup can move maintenance earlier. Pending sends suppress maintenance until the final send clears.

For bounded scanning implement [`ISagaPageQuery`](ISagaPageQuery.cs). Use exact names, stable provider key order, exclusive continuation and the same comparison rules as point lookup. Project the key and current version together. A nonterminal empty physical page needs a continuation token. A nonempty page resumes after the last key. All built-in providers support this contract. Explicit `ReadLimits` require it. Timer listing across keys requires it as well. Implement `ISagaMaintenanceQuery` for deadline execution.

The original [`ISagaOutboxQuery`](ISagaOutboxQuery.cs) filters by registered names for custom stores. Without `ISagaPageQuery`, resend checks one fixed prefix of up to 256 candidates using the original age cutoff. Failures on a full batch can still receive a version-checked timestamp refresh. A long blocked or foreign prefix can hide later candidates on these stores. Implement keyset paging when sharing a store or enabling quarantine.

For [duplicate recovery](SagaMessageRecovery.cs), built-in stores implement the optional [`ISagaPendingDeliveryQuery`](ISagaPendingDeliveryQuery.cs). Custom stores can implement it too. A decorator can forward `FindPendingKeysAsync` to the wrapped store. Match the exact saga name and include every key whose first pending message has the requested `InputReceipt`. Include terminal records and apply no resender age cutoff. `PendingDeliveryFilter.MayMatch` compares the first envelope’s receipt, including escaped values. Malformed Unicode in one receipt cannot interrupt recovery of other batches. Route66 reloads each candidate and checks ownership and delivery identity before sending.

Without this lookup, each duplicate checks **one page of up to 100 pending records per saga mapping** through `FindWithUnsentMessagesAsync`. Route66 requests the saga name filter when the store supports `ISagaOutboxQuery`. Otherwise unrelated saga names count toward the limit. This bounds the reads on redelivery. Matching work beyond that page stays pending for the [hosted resender](#consistency), so keep it running or implement the targeted lookup.

The [saga test guide](../Late4dTrain.Route66.Sagas.Tests/README.md) explains how to run `SagaStateStoreContractTests<TFixture>` and which environment variables enable each durable store. For custom stores, adapt the tests for the interfaces you implement. The [receipt recovery tests](../Late4dTrain.Route66.Inbox.Tests/SagaReceiptRecoveryTests.cs) show both the bounded fallback and a decorator forwarding the targeted lookup.

## Configuration

When `AddRoute66` was given configuration, `UseSagas` reads its `Sagas` section. The selected provider reads `Sagas:Store` when called without a connection string, database or factory. An options callback can override those values, including `EnsureCreated`. Explicit connection overloads use only code settings for the store. Saga definitions stay in code. See [Configuration](../../README.md#configuration-appsettingsjson-and-environment-variables) for the rules.

For example, supply `Route66__Sagas__Store__ConnectionString` through a private environment variable, pass `configuration.GetSection("Route66")` to `AddRoute66`, and select `sagas.UseSqlServerStore()` in code.

```json
{
  "Route66": {
    "Sagas": {
      "UnsentMessageResendInterval": "00:00:30",
      "HandledMessageIdsToKeep": 100,
      "Store": { "Schema": "messaging", "TableName": "Sagas", "EnsureCreated": true }
    }
  }
}
```

| Setting | Same as |
|---|---|
| `UnsentMessageResendInterval` | `UnsentMessageResendInterval`, a `TimeSpan` |
| `HandledMessageIdsToKeep` | `HandledMessageIdsToKeep` |
| `Store` for SQL Server or PostgreSQL | `ConnectionString`, `Schema`, `TableName`, `EnsureCreated` |
| `Store` for MongoDB | `ConnectionString`, `DatabaseName`, `CollectionName`, `EnsureCreated` |
| `Store` for Azure Tables | `ConnectionString`, `TableName`, `EnsureCreated` |

### Choosing the store

Choose the provider in code and set only its supported keys under `Route66:Sagas:Store`. See [store registration and configuration](../../README.md#store-registration-and-configuration) for the shared rules. Configure the same database or storage account, object names, [application source](#outbox-ownership-and-recovery), saga names and key selectors on every replica. Other `UseSagas` calls can add mappings without selecting another store.

## Worker and backlog observations

Select `Worker("workflow-sweeps", "sagas")` and `Work("workflow-backlog", "sagas")` in [Operations](../Late4dTrain.Route66.Operations/README.md). The first hosted sweep starts after the resend interval. Configure the startup timeout above that interval. A completed sweep includes the maintenance pass. Attempts count saved sends and deadline attempts. Only durable checkpoints and successful cleanup count as progress. Lost deadline claims and expired or replaced leases are recorded separately.

The optional [ISagaWorkQuery](SagaWorkProbe.cs) projects engine history and pending modification times without retrieving business state or outgoing batches. The runtime checks application ownership, endpoint and schema version before counting work. An eligible pending head counts once per saga after the resend interval and any later retry boundary. A blocked head prevents its timers and completion markers from being processed. An active timer lease delays eligibility without moving its original deadline.

The in-memory store uses the host's registered `TimeProvider` for insert and update times. When supplying your own `InMemorySagaStateStore` with a simulated clock, pass the same clock to its constructor and to the host so the worker and probe use the same resend cutoff.

Each poll examines at most 256 projected records across registered names, plus one record to detect overflow. Timing and count samples carry `Estimated` when truncated or when unreadable history prevents attribution. Treat those counts as lower bounds and inspect the owner directly before declaring the backlog empty. A custom store without the query reports unavailable.

## Logging

Saga steps log under the category `Late4dTrain.Route66.Sagas.SagaRunner`. Each entry carries `SagaName` and `SagaKey`.

| Level | What's logged |
|---|---|
| Debug | A saga started (5001), finished successfully (5002), was cancelled (5007) or retried after a conflict (5005) |
| Information | A message skipped as already handled, or ignored because its saga isn't running; the resender sending a saga's leftover messages |
| Warning | A step's messages that couldn't be sent after it was saved (they're kept with the saga), and a failed resend |
| Error | The resender failing to search the store |

**Saga keys are logged, so don't use personal data, such as an email address, as a key.** Saga state and message contents are never logged. See [Logging](../../README.md#logging) for the event IDs (5000–5999).

`SagaRecoveryOperations` logs deadline and marker maintenance failures as warning 5013. Warning 5014 identifies a newly quarantined deadline. The worker continues with other eligible keys.

**Metrics**
- `route66.saga.recovery` counts send and deadline deferrals, quarantines, resumes, completed deadlines and lost leases by outcome. Deadline decisions use `deadline_deferred`, `deadline_quarantined`, `deadline_resumed` and `deadline_executed`. `route66.saga.retry_age` records elapsed seconds since the first failed send at retry.
- **Conflicts:** `route66.saga.conflicts` counts steps run again because another message changed the saga first.
- **Skipped messages:** `route66.saga.skipped_messages` counts messages skipped as already handled, or because no saga was running for them.
- Both counters carry `route66.saga.name`. Skipped deliveries also have `route66.saga.skip_reason` set to `already_handled`, `not_running` or `instance_changed`. Saga keys are omitted to limit cardinality.
- **Spans:** a saga step runs inside its message's `handle` span. See [Tracing and metrics](../../README.md#tracing-and-metrics).

## Errors

| Situation | Thrown | Message |
|---|---|---|
| No store chosen in `UseSagas` | During `AddRoute66` | `Sagas need somewhere to keep their state: call UseInMemoryStore(), or a durable store's Use… method, inside UseSagas.` |
| A saga maps a message but doesn't implement the matching lifecycle handler interface | During `AddRoute66` | The error names the saga, role and required interface. |
| A saga has no `StartsWith` | During `AddRoute66` | `<Saga> has no message it StartsWith, so it could never begin.` |
| A message type mapped twice in one saga | During `AddRoute66` | `<Saga> already maps <Message>. …` |
| A saga maps a query | During `AddRoute66` | `A saga can only handle commands and events; <Message> is neither.` |
| A command handled by both a saga and an `ICommandHandler` | During `AddRoute66` | `Multiple command handlers registered for command type <FullName>. Exactly one handler is required.` |
| A version conflict exhausts the retry budget | When handling | `SagaConflictException` |
| A step requests both outcomes, explicitly or through its mapping | Before saving | `InvalidOperationException` |
| `EnsureCreated()` or `EnsureSagaStoreCreatedAsync()` for a store that doesn't implement `ISagaStoreSchema` | At startup | `InvalidOperationException`: `The saga store <Type> can't create its own schema: …` |
| A message gives no saga key | When handling | `InvalidOperationException`: `A message for <Saga> gave no saga key.` |
| An Azure Table store's state, unsent messages or handled IDs over 32,768 characters | When saving | `InvalidOperationException` |
| A SQL Server store's saga name over 200 characters, or key over 250 | When loading or saving | `InvalidOperationException` |
| `HandledMessageIdsToKeep` below 1 | During `AddRoute66` | `ArgumentOutOfRangeException` |
| `Named("")`, or whitespace | During `AddRoute66` | `ArgumentException` |

`SagaConflictException` carries the saga’s `SagaName` and `SagaKey`. Check these values when diagnosing competing updates.
