# Transactional outbox for producers and handlers

For registration, hosted maintenance and the in-memory store, reference [the DI package](../Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection/README.md). See [installation options](../../README.md#installing) for project references and package feeds.

`Late4dTrain.Route66.Outbox` lets a command or event handler save application data and outgoing commands and events in one local transaction. The receiver can finish a committed delivery when the broker is unavailable. A worker retries the saved messages after a restart. Dispatch is **at least once**.

For durable storage, choose the [SQL Server](../Late4dTrain.Route66.Outbox.SqlServer/README.md), [PostgreSQL](../Late4dTrain.Route66.Outbox.PostgreSql/README.md) or [MongoDB](../Late4dTrain.Route66.Outbox.MongoDb/README.md) provider. The in-memory store is for tests.

The outbox includes its own duplicate receipt. Choose the [standalone inbox](../Late4dTrain.Route66.Inbox/README.md) when a handler needs transactional duplicate detection with immediate sends. To use both in one application, give each a [disjoint handler selection](../Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers). Each store has its own receipt history. Before switching a contract, drain any pending outbox work and account for older messages that may run again.

## Producers in APIs and jobs

Use a producer when an application write and its messages must succeed together outside a handler. Register a stable `Source` shared only by replicas of that application. Use the same routes, wire names and snapshot settings on every replica. See [how to provision the store](#provision-an-outbox).

| Mode | Incoming work | Explicit producer operations |
| --- | --- | --- |
| Default | All ordinary handlers, or the selected contracts and endpoints | Disabled |
| `EnableProducers = true` | Same selection as the default | Enabled |
| `ProducerOnly = true` | No incoming policy. Combining this mode with a handler selection fails registration. | Enabled |

All modes register one store, dispatcher and hosted worker. Keep the host running or call [`DrainAsync`](#recovery-and-duplicates) regularly. Code sending through a router outside an enrolled callback still goes directly to the transport.

### Submit an order

This example uses the PostgreSQL provider and an existing `orders(id uuid PRIMARY KEY)` table. The application registers outgoing routes for the event and command and provides the database setting privately. Import `Late4dTrain.Route66.DependencyInjection` and `Late4dTrain.Route66.Outbox`.

```csharp
services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:orders-api");
    // Register OrderPlaced and CheckPayment on the application's transports.
    routes.UseOutbox(options =>
    {
        options.ProducerOnly = true;
        options.UsePostgreSqlStore(connection);
    });
});
```

Inject `IProducerOutbox` into the API endpoint. Use an idempotency key that survives HTTP retries and a fingerprint computed from the canonical immutable request, including its tenant. Keep the business ID stable. Only run enlisted database commands inside the callback.

```csharp
var result = await producer.ExecuteAsync(requestKey, fingerprint, async (writer, ct) =>
{
    var session = writer.GetRequired<IOutboxSession>();
    await using var insert = session.Connection.CreateCommand();
    insert.Transaction = session.Transaction;
    insert.CommandText = "INSERT INTO orders (id) VALUES (@id)";
    var parameter = insert.CreateParameter();
    parameter.ParameterName = "@id";
    parameter.Value = orderId;
    insert.Parameters.Add(parameter);
    await insert.ExecuteNonQueryAsync(ct);

    await writer.PublishAsync(new OrderPlaced(orderId), ct);
    await writer.ScheduleSendAsync(new CheckPayment(orderId), TimeSpan.FromHours(1), ct);
}, token);
```

Route66 reserves the operation before invoking the callback. The store commits the business write, operation record, immediate batch and schedules together. Route66 releases the transaction before attempting immediate delivery. If delivery fails, the worker can retry the original snapshot. Each scheduled child has its own due time and cannot block the immediate batch. For MongoDB, request [`IMongoDbOutboxSession`](../Late4dTrain.Route66.Outbox.MongoDb/README.md) and pass its session to every write.

Use `writer.GetRequired<T>()` for the provider's business session. Leave commit and disposal to the owner of the transaction. Every immediate or scheduled message in a transaction needs a distinct message ID. Route66 assigns these IDs automatically unless you explicitly supply one with `MessageScope.BeginSendingAs`.

| Outcome | Application action |
| --- | --- |
| `Committed` | The transaction committed. Return the saved message IDs and cancellation handles as needed. Delivery can still be pending. |
| `AlreadyCommitted` | A matching operation exists. The callback was skipped. Reuse `MessageIds` and `Schedules`. |
| `ProducerConflictException` | A different request reused a key, or the caller-owned transaction could not reserve it. Roll back any caller transaction and verify the original request. |
| `ProducerCommitIndeterminateException` | The commit response could not be confirmed. Look up the key with the original fingerprint and reconcile before retrying. |
| `Staged` | The caller must still commit its own transaction. Staging never dispatches. |

When an owned commit throws, Route66 releases the session and checks the stored generation, fingerprint, message IDs and schedule handles against the attempt. If it cannot confirm the exact result, it raises `ProducerCommitIndeterminateException`.

Use `await producer.FindAsync(requestKey, fingerprint, token)` outside the transaction after a lost response. A matching result is committed. A missing result alone cannot prove rollback. Reconcile with application state and retry only with the same identity. The library never automatically repeats the callback after a failed commit. Keep database uniqueness constraints beyond outbox retention. A completed operation may be purged and a later submission with the same key can run again.

### Recurring jobs

Give each occurrence its own key. Derive it from the original scheduled instant so a retry of that occurrence uses the same key even after a restart. For a job with no input beyond the occurrence, the operation version and instant identify the request.

```csharp
var instant = scheduledFor.UtcDateTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
await producer.ExecuteAsync($"billing/{instant}", $"invoice-v1/{instant}",
    (writer, ct) => writer.SendAsync(new GenerateInvoices(scheduledFor), ct), token);
```

### Join a transaction

Provision the store before opening the application transaction. For SQL, call `producer.StageAsync(transaction, key, fingerprint, callback, token)` with an active `DbTransaction` on the configured database. For MongoDB, import `Late4dTrain.Route66.Outbox.MongoDb` and pass an active session from the configured client. The callback runs after reservation and receives the writer for that same transaction. Commit only after successful staging. Roll back on **every** exception, including a duplicate, then check the committed operation using a new transaction or connection. Do not commit unrelated writes in a failed attempt. Polling discovers committed work without application notifications.

For EF Core on .NET 10, add `Late4dTrain.Route66.Outbox.EntityFrameworkCore` alongside the SQL provider. Import `Late4dTrain.Route66.Outbox.EntityFrameworkCore`. Keep the business write and `SaveChangesAsync` inside the reservation.

```csharp
await using var db = await factory.CreateDbContextAsync(token);
await using var transaction = await db.Database.BeginTransactionAsync(token);
await producer.StageAsync(db, requestKey, fingerprint, async (writer, ct) =>
{
    db.Orders.Add(new Order { Id = orderId });
    await db.SaveChangesAsync(ct);
    await writer.PublishAsync(new OrderPlaced(orderId), ct);
}, token);
await transaction.CommitAsync(token);
```

On a transient database error, [retry the entire transaction with a fresh context](../Late4dTrain.Route66.Outbox.EntityFrameworkCore/README.md#retry-the-entire-operation) and the original key and fingerprint. Route66 never owns the caller's connection, transaction, session or context.

### Durable scheduling in handlers

Inject `IOutboxScheduler` into an enrolled ordinary handler. The scheduler uses the same transaction as the handler receipt, including when the handler sends nothing immediately. This example assumes an application method that stores the cancellation handle using the same enlisted session.

```csharp
public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
{
    var handle = await scheduler.SchedulePublishAsync(
        new PaymentReminder(context.Message.Id), TimeSpan.FromDays(1), token);
    await SaveReminderIdAsync(session, context.Message.Id, handle.Id, token);
}
```

- The writer and scoped scheduler accept a nonnegative delay or an absolute `DateTimeOffset`. The store checks due times against its clock, rounding up to its precision. Work already due becomes eligible at commit. The worker uses a normal send or publish, even on Direct. Poll intervals and outages can delay delivery.
- Persist `handle.Id` to reconstruct an `OutboxScheduleHandle`. Use `producer.CancelAsync(handle, token)` outside a transaction or `writer.CancelAsync` or `scheduler.CancelAsync` inside a callback. An enlisted cancellation becomes effective only if the transaction commits. It succeeds only for that owner, before the original due time and while unleased. Deferring a failed send never reopens the cancellation window. A stale handle cannot cancel work created after retention.
- Router queries and the original router scheduling and withdrawal methods keep their immediate semantics. They do not participate in durable scheduling. Use the explicit writer or scoped scheduler for work that must roll back. Never nest producer operations in another callback, let a writer escape, or run parallel operations on the provider session.
- Every snapshot records its creation time (`CreatedAt`) separately from the optional event occurrence time (`occurredAt`). The dispatcher defers batches without `CreatedAt` and scheduled records containing more than one message. Due time and retry availability are store metadata. The original body, identity and correlation survive replay. A producer's `MessageIds` includes immediate and scheduled messages in capture order, and `Schedules` contains the original handles, even if later cancelled.
- Retention begins after the immediate batch and every child have completed or been cancelled. A pending child keeps the parent receipt and operation alive. The guarantee is local to the database transaction. HTTP calls, writes to other databases and commands outside the session require their own consistency strategy.

### Provision an outbox

1. Provision the [PostgreSQL](../Late4dTrain.Route66.Outbox.PostgreSql/README.md) or [SQL Server](../Late4dTrain.Route66.Outbox.SqlServer/README.md) tables and indexes, or the [MongoDB](../Late4dTrain.Route66.Outbox.MongoDb/README.md) collection and indexes. The initial schema includes handler receipts, producer operations and schedules. Repeating setup preserves committed work. Setup does not convert earlier development schemas.
2. For a new installation, enable `EnsureCreated()` for the first owned operation or worker sweep, or provision storage during deployment. Complete setup before borrowing a transaction or session. Verify submission, commit lookup, cancellation and replay before accepting traffic.
3. To stop publishing, disable new staging and keep workers running until outstanding schedules have been delivered, cancelled or reconciled. Retain operation records for the full deduplication window.

Custom stores implement [`IOutboxStore` and `IOutboxTransaction`](IOutboxStore.cs). `CommitAsync` saves the immediate payload, operation record and schedules atomically. `CancelAsync` stages a cancellation in the same transaction. Pass `null` for `OutboxBatch.DueAt` on immediate batches. Implement [`IProducerOutboxStore`](IProducerOutboxStore.cs) for producer lookup and cancellation, and `IBorrowedOutboxStore` to stage work in caller-owned transactions. The caller controls commit, rollback and disposal of any borrowed transaction.

## PostgreSQL example

Reference `Late4dTrain.Route66.Outbox.PostgreSql` to include the driver and registration methods.

Also reference `Microsoft.Extensions.Hosting` and the [Direct DI package](../Late4dTrain.Route66.Direct.Extensions.Microsoft.DependencyInjection/README.md). The example uses the .NET Generic Host with implicit usings. Supply `ConnectionStrings__Orders` privately and create an application table with `CREATE TABLE orders (id uuid PRIMARY KEY)`.

```csharp
using Late4dTrain.Route66.Abstractions.Handlers;
using Late4dTrain.Route66.Abstractions.Messages;
using Late4dTrain.Route66.Abstractions.Routers;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Outbox;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

var builder = Host.CreateApplicationBuilder(args);
var connection = builder.Configuration.GetConnectionString("Orders")
    ?? throw new InvalidOperationException("Configure the Orders database.");

builder.Services.AddRoute66(builder.Configuration.GetSection("Route66"), routes =>
{
    routes.Source = new Uri("urn:shop:orders");
    routes.UseDirect(direct =>
    {
        direct.Receive<PlaceOrder>().WithHandler<PlaceOrderHandler>();
        direct.Receive<OrderPlaced>().WithHandler<NotifyKitchen>();
    });
    routes.UseOutbox(outbox =>
    {
        outbox.For<PlaceOrder>();
        outbox.UsePostgreSqlStore(() => new NpgsqlConnection(connection)).EnsureCreated();
    });
});

using var host = builder.Build();
await host.StartAsync();
await host.Services.GetRequiredService<ICommandRouter>().SendAsync(new PlaceOrder(Guid.NewGuid()));
await host.StopAsync();

public sealed record PlaceOrder(Guid Id) : ICommand;
public sealed record OrderPlaced(Guid Id) : IEvent;

public sealed class PlaceOrderHandler(IOutboxSession session) : ICommandHandler<PlaceOrder>
{
    public async Task HandleAsync(IMessageContext<PlaceOrder> context, CancellationToken token)
    {
        await using var insert = session.Connection.CreateCommand();
        insert.Transaction = session.Transaction;
        insert.CommandText = "INSERT INTO orders (id) VALUES (@id)";
        var id = insert.CreateParameter();
        id.ParameterName = "@id";
        id.Value = context.Message.Id;
        insert.Parameters.Add(id);
        await insert.ExecuteNonQueryAsync(token);

        await context.PublishAsync(new OrderPlaced(context.Message.Id), token);
    }
}

public sealed class NotifyKitchen : IEventHandler<OrderPlaced>
{
    public Task HandleAsync(IMessageContext<OrderPlaced> context, CancellationToken token)
    {
        Console.WriteLine($"Committed order {context.Message.Id}, event {context.MessageId}");
        return Task.CompletedTask;
    }
}
```

For **SQL Server**, reference `Late4dTrain.Route66.Outbox.SqlServer`, use `uniqueidentifier` for the order ID and remove the `Npgsql` import. Set the store registration to `outbox.UseSqlServerStore(() => new Microsoft.Data.SqlClient.SqlConnection(connection)).EnsureCreated()`. The same handler works. Each factory call must return a fresh connection. Route66 opens it and owns both the transaction and connection.

To send to a broker, replace the outgoing Direct event route with a [Service Bus](../Late4dTrain.Route66.AzureServiceBus/README.md) or [RabbitMQ](../Late4dTrain.Route66.RabbitMq/README.md) publish route. Leave the handler and its database code unchanged. The incoming message can also arrive from either broker.

## Transaction boundary

1. `For<T>()` selects the **incoming** handler contract across all receivers. Use `For<T>("notifications")` for one event on one named receiver or `ForEndpoint("notifications")` for its entire group. Omitting all selections covers all ordinary commands and events. Register `UseOutbox` once for a service collection and select one store.
2. Route66 reserves a receipt for this application and incoming delivery. A committed receipt skips the ordinary handlers on redelivery. Set a stable `Source` shared by replicas and distinct across applications. Broker receipts use the producer source, message ID and any assigned endpoint name. Direct uses the message ID. A new Direct send normally creates a new ID.
3. Inject `IOutboxSession` into a scoped or transient handler and read its properties inside `HandleAsync`. Assign the supplied transaction to **every** database command. Independently opened connections, external APIs, files and other databases are outside this transaction. Never commit or dispose the session yourself.
4. Await `SendAsync` and `PublishAsync` through the context or an injected Route66 router. Each call validates its route and takes a JSON snapshot with its own ID, correlation and causation. It completes when buffered. The handler must await all its work. Router queries, scheduling and cancellation happen immediately. Use the scoped `IOutboxScheduler` for transactional schedules.
5. Before commit, a handler error, serialization error or cancellation rolls back the reservation and enlisted writes. A [handler retry](../../README.md#handler-retries-and-recoverability) starts with a fresh transaction and empty buffer. Event subscribers run in registration order. An exception in a later subscriber rolls back all ordinary subscribers' enlisted writes.
6. Route66 commits the receipt and ordered batch with the application writes, releases the transaction and attempts delivery. A post-commit delivery failure leaves pending work. It does not undo the order or retry the original handler. A Direct recipient therefore runs after the parent commit and may run later during recovery.

**Background work.** Route66 closes the batch when the handler group returns. A child task that inherited the capture and tries to send or publish through the same router after that point gets `InvalidOperationException`. A separate worker using the original message context can [continue the conversation](../../README.md#correlation-and-causation), but its send is outside the original transaction and can succeed even if the handler rolled back.

### Events shared with sagas

When a redelivery finds a committed receipt, the dispatcher checks for any ordinary batch due for dispatch. Route66 skips subscriber callbacks and saga lifecycle steps. It checks for pending saga sends from the original delivery in saga registration order, including when decorators wrap the adapters. Recovery uses the saved delivery identity and leaves a replacement saga at the same key untouched.

An outbox event shared by ordinary subscribers and sagas bypasses [handled-message cache](../../README.md#messages-delivered-more-than-once) reads and writes. A message handled exclusively by saga adapters keeps the configured cache and creates no ordinary receipt. A cache hit can still retry saved saga sends. Ordinary outbox contracts without sagas retain their usual broker cache behavior.

The saga runner suspends the ordinary outbox while it runs a command or event, even when a decorator calls the adapter. The decorator's sends before and after the call remain in the surrounding ordinary batch. A rollback can discard those sends while the saga's saved messages remain available for delivery. If a committed receipt skips the decorator on redelivery, [saga recovery](../Late4dTrain.Route66.Sagas/README.md#shared-events-and-ordinary-receipts) can retry saved messages without invoking the decorator again.

If you remove the last ordinary subscriber or decorator, built-in outbox stores still check for a committed receipt before running independent handlers on a cache miss or when no cache is configured. This check also applies when there is no registered recovery participant. Both pending and completed receipts count. A matching receipt allows dispatch of a due ordinary batch and recovery of saved saga sends. Custom stores can implement [`IOutboxReceiptLookup`](../Late4dTrain.Route66.Outbox/IOutboxStore.cs) to support this check.

## Recovery and duplicates

Dispatching a command or event outside the handler selection does not resolve the outbox store. The hosted worker resolves the store independently to recover previously committed work.

`UseOutbox` registers a hosted worker. Keep the host running for automatic sweeps. A manually built provider can call `await provider.GetRequiredService<OutboxDispatcher>().DrainAsync(token)` repeatedly. It returns the number of batches claimed, including deferred failures. The worker also removes expired **completed** receipts. Pending batches remain until delivered. No handler instance, open transaction or in-memory timer is required to resume pending work in a durable store.

Replicas use leases and conditional updates. Each confirmed message advances the saved cursor. A later failure leaves the successful prefix alone. A crash between a successful send and its progress write can repeat that send. A lease that expires while delivery is still running can also produce a duplicate. Choose a lease long enough for the entire batch, including Direct handler retries, or use [renewal](#renewable-leases). Every replay uses the original outgoing IDs. Make consumers idempotent. Ordering applies within a batch only.

Route66 serializes each captured message and checks that the registered contract can read the snapshot before commit. It reads the snapshot again at dispatch. Keep constructors and JSON converters free of side effects. Invalid snapshots fail inside the callback so the transaction owner can roll back.

Use equivalent routes, type names and serializer settings on every replica. The outbox stores the mapped contract name and operation and only resolves registered outgoing routes. Keep those names stable with `[MessageType]`. Pending work follows the current route. Drain before changing `Source`. For a retired contract, drain or install an explicit mapping before removing the old route.

### Renewable leases

Set `DeliveryTimeout` for a finite per-message send budget with unlimited retries, or configure `MaxDeliveryAttempts` for [quarantine](#quarantine-and-resume). This budget includes saved-contract conversion. Bounded attempts automatically select a five-minute send budget unless overridden. If both settings are omitted, the original fixed lease and unlimited retries apply. Keep the options identical across replicas.

Before each protected send the dispatcher extends the current lease, then renews it about every third of `LeaseDuration` while publication is pending. Choose a lease that allows several round trips to the store, including a checkpoint. Keep the send budget large enough for admission, broker retries and Direct handler retries. The dispatcher requests cancellation after a timeout or lost renewal. Code that ignores cancellation can still finish later. A late result cannot checkpoint a new owner's work.

With an attempt limit, the first extension for an item also saves an in-flight marker. A checkpoint or failure write clears the marker atomically. If the lease holder disappears, the next claimant charges the unresolved attempt once and defers or quarantines the item before sending again. This is conservative even when a process stops between saving the marker and calling the broker. An unresolved attempt's retry age starts when the marker was created. An unacknowledged renewal leaves the lease to expire. A subsequent worker can then reconcile the marker.

On `delivery_unknown`, check the original message ID against downstream receipts and effects before resuming. A timeout cannot establish whether publication happened. Keep the recovery policy enabled until all markers have been reconciled. If a worker encounters an unreadable marker or lacks an attempt limit for existing marked work, it leaves that work pending and logs a failure.

Custom stores enabling either option must implement [IOutboxLeaseStore](IOutboxStore.cs). An attempt limit also requires [IOutboxRecoveryStore](IOutboxRecoveryStore.cs). Validate these capabilities at dispatcher resolution. Apply the store clock, owner, receipt, lease, current cursor and pending-state conditions atomically. Reject a second marker, preserve the first across heartbeats and replacement claims, and clear it in the same transaction as advancement or recorded failure. The [shared contract tests](../Late4dTrain.Route66.Outbox.Tests/Fixtures/OutboxRecoveryFixture.cs) exercise these conditions.

### Replay a retired contract

Register the replacement outgoing route and map its predecessor inside `UseOutbox`. This example assumes `OrderPlaced` takes an integer order ID, `IssueReceipt` still accepts the old JSON shape and the operator has configured a stable source.

```csharp
routes.UseOutbox(options =>
{
    options.UsePostgreSqlStore(database);
    options.MaxDeliveryAttempts = 5;
    options.MapSavedEvent<OrderPlaced>("shop.order.v1",
        body => new OrderPlaced(body.GetProperty("Number").GetInt32()));
    options.MapSavedCommand<IssueReceipt>("shop.receipt.v1");
});
```

Mappings apply to ordinary batches, producer messages and schedules. Each operation and retired wire name has one destination. The dispatcher checks that the destination is registered and that the retired name is no longer active for that operation. Incoming aliases have no effect on saved sends. Use the overload without a converter only if the new type can read the saved JSON with the configured `SerializerOptions`.

Keep converters pure and deterministic. Each delivery attempt reads the original snapshot and converts it once. A missing route or failed conversion leaves the cursor at that message. A configured retry budget can [quarantine it](#quarantine-and-resume). Install the corrected mapping on every replica, reconcile any prior effect, then resume. The saved payload and producer ledger stay intact.

The outgoing ID, correlation, causation, subject, schema, selected extensions, stream key, sequence and occurrence survive a retry. The writer's explicit `occurredAt` overrides the time in `MessageScope.BeginEvent(...)`. Older snapshots without an occurrence keep it unknown even if the creation time and scheduled due time are available. The replacement route emits its current type name. Check the retained schema identifier remains appropriate for that contract before mapping.

### Quarantine and resume

By default the worker retries every failed message after `RetryDelay` until delivery succeeds. Set a stable `Source` and a retry budget on every replica to stop repeated failures at a specific position. These settings apply to ordinary handlers, producers and scheduled messages.

```csharp
routes.Source = new Uri("urn:shop:orders-api");
routes.UseOutbox(options =>
{
    options.UsePostgreSqlStore(connection);
    options.RetryDelay = TimeSpan.FromMinutes(5);
    options.MaxDeliveryAttempts = 6;
    options.MaxDeliveryAge = TimeSpan.FromHours(2);
    options.DeliveryTimeout = TimeSpan.FromMinutes(3);
});
```

Suppose the batch contains A, B and C. A succeeds, then B fails. The saved cursor stays at B, and C waits. In this configuration the first failure counts as one attempt. After six failures at B, or if its retry window has expired when the worker next claims it, the store quarantines the batch. A crash after transport confirmation and before the checkpoint can still repeat a send. A failed progress write cannot replace a newer worker's cursor.

Quarantine keeps the payload, receipt, producer operation, original due time and outstanding child count. Neither a sweep, a targeted duplicate nor expiry cleanup can drain or delete the quarantined batch. Other batches, including independently scheduled children, can continue. Once a position advances, the next message gets its own budget. A failed recovery write leaves the lease to expire so another worker can retry.

Before retrying, the dispatcher compares the saved digest and due time with the claimed batch and checks that the cursor has not moved backwards. A mismatch produces `snapshot_conflict` and quarantines the batch without sending or overwriting the original evidence. Reconcile the store against its trusted snapshot and downstream receipts before resuming. If the conflict persists, the worker quarantines the batch again.

If the recovery metadata is unreadable or disagrees with the stored receipt ID or quarantine revision, the summary shows `invalid_record` and `CanResume == false`. Use its storage ID to continue paging and investigate the affected record directly. Resume remains blocked until the metadata is reconciled with a trusted source.

#### Operator procedure

1. Restrict `OutboxRecovery` to authorised operators. Use `ListAsync` to page quarantines for the configured application. Pass the last ID as `afterId` for the next page. The page size is 1–500. `PreviewAsync` returns the last failure and resume history while the record is retained. The preview omits the payload, exception and credentials. A historical failure with `Quarantined == false` may already have completed.
2. Inspect the receipt ID, zero-based cursor, message ID, due time, digest, failure reason and attempts. For `route`, restore the original wire name and route or [map the retired contract](#replay-a-retired-contract). For `invalid_snapshot`, verify the envelope, reader and converter. For `send`, check the serializer, destination and consumers. For `checkpoint`, reconcile the downstream effect by message ID before resuming. For `budget_expired`, verify that service has recovered. Keep the stored payload intact.
3. Record a new operation ID and a brief, non-sensitive reason in your incident record. Reuse that ID, revision and reason if the resume response is lost. Never use a new revision without reviewing the new failure.

```csharp
var recovery = provider.GetRequiredService<OutboxRecovery>();
var page = await recovery.ListAsync(afterId: null, pageSize: 50, cancellationToken: token);
var failure = await recovery.PreviewAsync(receiptId, token);
if (failure is { CanResume: true })
{
    var accepted = await recovery.ResumeAsync(failure.Id, failure.Revision, operationId,
        "Queue binding restored and projection reconciled", token);
    // If refused, refresh the preview before deciding whether to try again.
}
```

Only one request can release the inspected revision. The same accepted operation returns true again while retained, even if the batch has since failed again. A competing operation, stale revision, different reason or foreign receipt returns false. The worker sends B and then C under their original IDs. In a process without a hosted worker, call `OutboxDispatcher.DrainAsync` from the normal polling loop. A resume resets the current position's budget and records the operator reason, previous attempts, revision and timestamps. The completed receipt or scheduled child's payload-free audit expires after `Retention`. Export it before then if required.

Custom providers implement [`IOutboxRecoveryStore`](IOutboxRecoveryStore.cs) to enable this option. Return the storage key and quarantine revision alongside the opaque data in each `OutboxRecoveryRow` for lookup and paging. Keep the opaque recovery data on each claim and check the current cursor and unexpired lease in the same write that records a failure. Exclude quarantines from every claim, cancellation and purge. Persist the new audit and restore eligibility in one conditional update. Enabling a budget on a store without this capability fails when the dispatcher resolves. The in-memory provider demonstrates the protocol but loses all data on process exit.

## Settings and provisioning

Pass `configuration.GetSection("Route66")` to `AddRoute66` and call `UseOutbox` in code. The callback chooses the store, filters and any overrides. A section alone does not enable the outbox.

```json
{
  "Route66": {
    "Outbox": {
      "Store": { "EnsureCreated": false },
      "PollInterval": "00:00:10",
      "RetryDelay": "00:00:30",
      "LeaseDuration": "00:02:00",
      "Retention": "7.00:00:00",
      "BatchSize": 100
    }
  }
}
```

| Option | Meaning |
|---|---|
| `ProducerOnly` | Enable explicit producers without enrolling handlers. Defaults to false. |
| `EnableProducers` | Enable explicit producers alongside enrolled handlers. Defaults to false. |
| `Store:EnsureCreated` | Create the store on first owned use or sweep. Provision before borrowing a transaction. Application tables are always your responsibility. |
| `PollInterval` | Time between worker sweeps. |
| `RetryDelay` | Minimum delay before another attempt after a dispatch failure. Independent of the handler retry policy. |
| `MaxDeliveryAttempts` | Positive failure limit per position, including the initial send. Omit for unlimited fixed-delay retries. Requires explicit `Source`. |
| `MaxDeliveryAge` | Retry window starting at the first failure at this position. Defaults to one day and applies only with `MaxDeliveryAttempts`. |
| `LeaseDuration` | Time before another dispatcher can recover an abandoned batch. |
| `DeliveryTimeout` | Optional timer per outgoing send. Enables renewal. Defaults to five minutes with `MaxDeliveryAttempts`. Must fit a .NET timer. |
| `Retention` | Minimum time to retain a completed receipt for duplicate detection. After removal the same ID can run again. |
| `BatchSize` | Maximum claims per sweep and maximum completed receipts purged by a manual or default sweep. |
| `Cleanup` | Optional [worker catch-up limits](../../README.md#receipt-cleanup). A busy dispatcher starts at most one page. |
| `SerializerOptions` | Code-only `JsonSerializerOptions` for snapshots. Register converters for types that need them, including polymorphic contracts. Verify round trips before deployment. |

Durations must be at least one millisecond. The poll interval must also fit a .NET timer. For production provisioning, run `await provider.GetRequiredService<IOutboxStore>().InitializeAsync(token)` with schema permissions ahead of the application, then keep `EnsureCreated` off. The SQL providers use `dbo.route66_outbox` or `public.route66_outbox`. The [PostgreSQL definitions](../Late4dTrain.Route66.Outbox.PostgreSql/PostgreSqlOutboxStore.cs) and [SQL Server definitions](../Late4dTrain.Route66.Outbox.SqlServer/SqlServerOutboxStore.cs) include the primary key and indexes for pending, completed and quarantined work. Run against SQL Server 2016 or later or PostgreSQL with `SKIP LOCKED` support. Use a dedicated database user with the required read and write access. Protect the stored JSON like business data.

## Monitoring and test stores

Use [Operations](../Late4dTrain.Route66.Operations/README.md) with `Worker("dispatcher", "outbox")` and `Work("pending-orders", "outbox")`. Each process reports its own sweep completion, batch attempts, saved checkpoints, lost leases and purges. Immediate dispatch also contributes attempts and progress. One successful empty sweep refreshes the heartbeat without reporting delivery.

The optional [IOutboxWorkQuery](IOutboxStore.cs) counts claimable batches and scheduled children for the configured owner, including expired leases. It excludes live leases, quarantines, future schedules and parents waiting only on children. Eligible retries are due records carrying durable recovery metadata. Their age starts at current availability. Overdue schedule age starts at the original deadline and continues during backoff, a lease or quarantine until the child finishes. Completed receipts use the cleanup retention cutoff. SQL and MongoDB use their store clocks. Show a single owner's counts once across replicas and preserve unavailable results for stores without the query.

Check [outbox logs](../../README.md#log-events) for duplicates (6001), pending send failures (6002), store or sweep failures (6003), lost leases (6004), transaction cleanup errors (6005) and completed batches (6006). Investigate repeated failures before changing a pending record. Restore the missing route or service, then wait for the next sweep or call `DrainAsync`.

`UseInMemoryStore()` exercises buffering, leases and duplicate detection in a single process. It cannot enlist database writes and loses its contents at restart. Use `UseStore(...)` for a custom [transaction and store implementation](IOutboxStore.cs). The implementation must reserve and commit receipts atomically with its business transaction, fence stale workers and never remove pending batches during cleanup. See the [test guide](../Late4dTrain.Route66.Outbox.Tests/README.md).

| Registration | Who disposes the store? |
|---|---|
| `outbox.UseStore(store)` | The caller, after every provider sharing that instance has stopped. |
| `outbox.UseStore(provider => new MyOutboxStore(...))` | Each service provider disposes its own singleton when it shuts down. |

## Nested Direct deliveries

A nested call cannot reuse an active ancestor’s reservation. The guard checks the consumer, delivery key and storage resource before it opens a connection. Both features share this check. Keep their tables or collections separate because they have different storage contracts. Direct sends normally get a fresh ID.

For memory stores the resource is the store instance. For SQL it is the table or lock resource in the configured database. MongoDB uses the configured servers, database and collection. A connection factory can hide its target. Give independent databases distinct `ReservationDomain` values when they use the same resource names, and give aliases of one database the same value. See [nested deliveries](../../README.md#nested-deliveries-and-reservations). Wrappers should forward `IReservationDomain.ReservationDomain` and read-only lookup. If either store lacks a domain, the same consumer and delivery ID conflict with an active ancestor across both features.
