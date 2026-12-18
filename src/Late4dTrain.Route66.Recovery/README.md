# Durable broker recovery

When a database outage lasts longer than the local retry budget, save the failed delivery and release the broker slot. A worker invokes the original queue or subscription processor on a new scope. It does not publish an event to the topic or exchange again. This is at-least-once delivery. A committed application effect can repeat after a lost checkpoint, so use the [inbox](../Late4dTrain.Route66.Inbox/README.md), [outbox](../Late4dTrain.Route66.Outbox/README.md) or an application idempotency key.

## Configure a consumer

Install the transport DI package and one recovery provider. Choose [PostgreSQL](../Late4dTrain.Route66.Recovery.PostgreSql/README.md), [SQL Server](../Late4dTrain.Route66.Recovery.SqlServer/README.md) or [MongoDB](../Late4dTrain.Route66.Recovery.MongoDb/README.md). The example assumes an application event, its handler, and broker and database settings from private configuration.

```csharp
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Recovery;

services.AddRoute66(routes =>
{
    routes.Source = new Uri("urn:shop:projection");
    routes.UseRecoverability<OrderPlaced>(local => local.MaxRetries = 2);
    routes.UseRecovery(options =>
    {
        options.UsePostgreSqlStore(database);
        options.Policy.EnsureCreated = true;
        options.Policy.MaxAttempts = 2;
        options.Policy.InitialDelay = TimeSpan.FromMinutes(10);
        options.Policy.MaxAge = TimeSpan.FromHours(12);
    });
    routes.UseRabbitMq(broker, queue => queue.Receive<OrderPlaced>()
        .WithHandler<Projection>()
        .RequireHandler()
        .DurableRetry("orders.board", deadLetterQueue: "board.dead")
        .From("board"));
});
```

Use the same application source, logical endpoint ID, entity binding and store on every replica. A logical ID denotes exactly one participating queue or subscription in that application. It must not contain credentials, deployment IDs or machine names. A changed or missing binding blocks replay. Independently deployed consumers should use distinct sources so their ordinary inbox or outbox receipts remain independent. All handlers in one endpoint share an attempt and may repeat together.

For Service Bus, use the [queue or subscription example](../Late4dTrain.Route66.AzureServiceBus/README.md#durable-retry-and-dead-letter-import). Queries and Direct calls keep their usual behaviour. An endpoint that omits `DurableRetry` uses the transport's existing local retry and rejection policy. [Registration and defaults](../Late4dTrain.Route66.Recovery.Extensions.Microsoft.DependencyInjection/README.md) cover provisioning, clocks and worker limits.

## Delivery lifecycle

1. Check the owner, endpoint, producer source and message ID before attempting new work. A matching pending, leased, quarantined or retained completed record permits settlement without running the handler or changing its budget. A different payload or conflicting metadata under that identity is isolated as a blocked quarantine.
2. Run ordinary dispatch, including any committed receipt probe, deserialization outside the transaction, atomic reservation, callback, commit, disposal and outgoing dispatch. Explicit rejection, malformed inputs and permanent predicate decisions keep the normal dead-letter path. A failed retry predicate is a permanent decision. Shutdown does not create a retry.
3. When a retryable handler fails after its last local attempt, save a copy of the envelope and first failure time. Only the confirmed write or an identified matching record permits acknowledging the original. A store failure or uncertain write leaves the broker responsible. An opted-in saga can also request delayed delivery before committing a receipt.
4. The worker claims due work conditionally and renews the lease while dispatch is active. A replacement worker fences earlier revisions. Interrupted attempts count separately. Their first-failure age still bounds retries. The example permits three local calls on initial delivery and three on each of two delayed attempts, for nine calls before quarantine under continuous failure.
5. A permanent replay failure, exhausted budget or missing endpoint parks the record. A worker checks its current attempt limit before replay, including after a configuration change. For an event, replay requires a subscriber unless a duplicate check confirms earlier success. Losing the last subscriber parks the original payload with `handler_missing` even when the live receiver accepts optional events.
6. Success discards the original body and trace headers and retains an identity and digest marker until expiry. A later redelivery after expiry may run again.

### Changing event contracts and filters

Keep the same endpoint ID and physical binding for a saved event. [Deploy the converter](../Late4dTrain.Route66.Core/README.md#event-contracts-and-metadata) before withdrawing the old contract. Replay uses the saved producer tuple, original bytes, wire name and approved metadata. The recovery span links to the original trace when available. A changed subject, schema, sequence or approved extension under an existing identity is a conflict. When a new filter excludes a previously deferred event the worker checks for committed work first. Without confirmation it keeps the payload in quarantine as `filter_changed`. Restore the filter and reconcile effects before resuming.

Enabling a named endpoint on a previously unnamed receiver changes the receipt key. Drain outstanding work under the old configuration or [explicitly reconcile receipts](../Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers) during a coordinated cutover. A retained retry still belongs to its original endpoint. Never reuse a retired ID for another consumer.

## Observing the recovery worker

Select `Worker("delivery-retries", "recovery")` and `Work("delayed-orders", "recovery")` in [Operations](../Late4dTrain.Route66.Operations/README.md). The [optional store query](RecoveryWorkProbe.cs) groups index fields for the configured owner without returning documents, acquiring leases or changing the retention clock. An unsupported query reports unavailable. Use one observation per shared owner across replicas.

Due retries include pending rows ready for a claim and expired leases. Quarantines, live leases and expired completion markers have separate counts. An empty sweep advances the worker heartbeat. An actual replay attempt increments the local attempt counter, and confirmed completion or marker purge advances progress. A rejected renewal or final lease check records a lease loss.

## Inspect a single endpoint

Use an authorised [management endpoint](../Late4dTrain.Route66.Operations.Recovery/README.md) for operator requests. A trusted in-process caller can also page by endpoint with a cancellation token and a deadline.

```csharp
using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
deadline.CancelAfter(TimeSpan.FromSeconds(10));
var page = await worker.ListQuarantinePageAsync("order-board", after, 25, deadline.Token);
foreach (var item in page.Items)
    Console.WriteLine($"{item.Key} {item.Revision} {item.CanResume}");
after = page.Next;
```

Start with `string? after = null`. Request 1–100 entries per call. Always pass the returned `Next` unchanged and stop when it is null. Each page reads one metadata range and at most one document per selected entry to verify its current revision, status, endpoint and eligibility. A stale or corrupt entry can leave a page short or empty. Concurrent additions before the cursor appear on a fresh pass. The cursor remains usable if an earlier result has already been resumed.

The cursor protects the last physical position and is scoped to the application source, endpoint, binding and optional management alias. It grants no permissions. By default cursors expire when the process exits. For multiple replicas or restarts, supply the same private, randomly generated 32-byte key to `options.Policy.UseCursorSigningKey(key)` inside `UseRecovery`. Supply it from a secret store and keep it out of logs. Restart pagination after rotating the key. The older `ListQuarantinedAsync` method returns only the visible items from a physical page and accepts an existing endpoint key as its starting position.

Implement [IRecoveryEndpointQuery](IRecoveryStore.cs) on custom stores and decorators for bounded inspection. Persist the dispatcher's `RecoveryRow.EndpointId` alongside every document. Seek by owner, endpoint, quarantine status and ordinal key, then apply the limit. Restrict point reads by owner, endpoint and key and, during listing, the quarantine revision. A store without this capability gets `NotSupportedException` on scoped listing. Point operations still check the stored endpoint after a single-key read. The owner-wide `ListAsync` method is for trusted local maintenance only.

## Recovery runbook

Restrict these APIs to authorised operators. The runtime exposes metadata through the dispatcher. The store holds confidential payloads and headers. Restrict direct store access, configure encryption and backups, set an appropriate retention window and monitor storage growth. Quarantined work never expires automatically.

1. Inspect `route66.recovery.oldest_due` and `route66.recovery.operations`. A growing backlog with few claims calls for checking the worker, storage reachability, clocks and leases. Repeated lease losses can mean an overloaded host. Pause intake if storage cannot safely accept handoffs.
2. Use `ListAsync(after, limit, token)` and pass the last key as the next cursor. Inspect `PreviewAsync` before acting. Review the endpoint, contract, digest, first failure, attempt totals, blocked reason and prior audit entries. Summaries omit the payload and exception text.
3. For a missing route or handler, restore the binding, contract and subscriber on every replica before resuming. For an outage, verify the dependency and inspect already committed effects first. For conflicting, malformed or unreadable evidence, investigate the protected source data and reconcile externally. A damaged document appears as `invalid_record`. The receiver cannot use it to confirm a duplicate. Automatic replay of ambiguous work is disabled.
4. For native dead letters, provision a dedicated [RabbitMQ queue](../Late4dTrain.Route66.RabbitMq/README.md#durable-retry-and-dead-letter-import) or enable the [Service Bus dead-letter subqueue](../Late4dTrain.Route66.AzureServiceBus/README.md#durable-retry-and-dead-letter-import). Explicitly import a bounded page from the original endpoint. A failed handoff leaves the source recoverable. Imported work requires an explicit resume.
5. Resume one reviewed item with the previewed revision, a stable operation ID and a short, non-sensitive reason. Repeating an identical operation returns its original audit entry. A concurrent change, wrong owner or reused operation ID with changed arguments fails. A new budget preserves prior attempts, audit history and the original message ID.

   Operator IDs, reasons and operation IDs must be well-formed Unicode without control characters. If the operator host clock lags a previous decision, the next retry budget starts no earlier than the previous budget. Synchronise clocks across all replicas.

```csharp
var worker = provider.GetRequiredService<RecoveryDispatcher>();
var item = await worker.PreviewAsync(key, token);
if (item?.CanResume == true)
{
    var audit = await worker.ResumeAsync(key, item.Revision, repairTicket,
        "Projection database restored", token);
}
```

6. Verify the downstream effect and the completion marker. A Generic Host runs the worker. In a manual host call `await worker.DrainAsync(token)` on a regular schedule, even after an empty result. Before rollback pause new handoffs, drain pending work, retain the store and reconcile outstanding effects. Keep a worker that understands every retained state.

For a committed outgoing failure, repair the [outbox](../Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume) or [saga](../Late4dTrain.Route66.Sagas/README.md#quarantine-and-resume) record in its own store. Retrying the incoming message cannot recreate an already committed operation.
