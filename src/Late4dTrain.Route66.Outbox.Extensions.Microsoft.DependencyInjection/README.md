# Register the Route66 outbox with Microsoft DI

For the in-memory store or a custom provider, [add a reference](../../README.md#installing) to `Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection`. Each database provider already references this registration package. Import `Late4dTrain.Route66.DependencyInjection` and register your handlers and routes.

```csharp
services.AddRoute66(routes =>
{
    routes.UseOutbox(options =>
    {
        options.For<AcceptOrder>();
        options.UseInMemoryStore();
    });
});
```

Select one store for the service collection. The in-memory implementation is local to the process and cannot enlist database writes. With no handler filters, the default policy covers all ordinary commands and events. Use `For<T>("notifications")` for one event on a named receiver, or `ForEndpoint("notifications")` for every event there. Use [disjoint handler selections](../Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers) if both features run in the same provider. Queries always bypass this boundary.

To catch up aged receipts, set `options.Cleanup = new CleanupOptions { PageSize = 250, MaxPages = 4, TimeBudget = TimeSpan.FromSeconds(2) };` or bind `Route66:Outbox:Cleanup`. The [cleanup budgets](../../README.md#receipt-cleanup) apply to the hosted worker. Manual `DrainAsync` returns the number claimed and purges one page using `BatchSize`.

For [saved sends](../Late4dTrain.Route66.Outbox/README.md#replay-a-retired-contract), register `MapSavedEvent<T>` or `MapSavedCommand<T>` in code with the retired wire name and, if needed, a pure JSON converter. These mappings apply to replay only.

Set `options.DeliveryTimeout = TimeSpan.FromMinutes(3)` or bind `Route66:Outbox:DeliveryTimeout` to enable [renewable leases](../Late4dTrain.Route66.Outbox/README.md#renewable-leases) with a per-send deadline. Configuring `MaxDeliveryAttempts` also enables renewal and sets the deadline to five minutes unless overridden. Both settings require `IOutboxLeaseStore`. All built-in providers implement this capability.

- Use `UseStore(instance)` for a borrowed store or `UseStore<TStore>()` and `UseStore(provider => new MyStore(...))` for a container-owned singleton.
- For [configuration binding](../../README.md#store-registration-and-configuration), pass the `Route66` section to `AddRoute66`. Provider methods without a connection argument bind `Outbox:Store`. Code can override provider options. Keep secrets outside configuration files in source control. Explicit connection overloads configure the store in code.
- Chain `.EnsureCreated()` to opt into lazy provisioning on the first delivery or worker pass. The host runs batch dispatch and cleanup. Initializing Route66 objects never creates business tables.
- A provider can register `options.AddSession<TSession, TProxy>()`. Its scoped proxy injects `IOutboxSessionAccessor` and calls `GetRequired<TSession>()` from its property getters only during a callback. The transaction implements the session interface. Route66 controls disposal.

For [APIs and jobs](../Late4dTrain.Route66.Outbox/README.md#producers-in-apis-and-jobs), set a stable `routes.Source` and use `options.ProducerOnly = true` without handler filters, or `options.EnableProducers = true` alongside the handler selection. Both register `IProducerOutbox` and use the same store and worker. These flags also bind from the `Outbox` configuration section. In enrolled handlers, inject [`IOutboxScheduler`](../Late4dTrain.Route66.Outbox/README.md#durable-scheduling-in-handlers) for transactional scheduling.

To [quarantine failed sends](../Late4dTrain.Route66.Outbox/README.md#quarantine-and-resume), configure a stable `Source` and a positive `MaxDeliveryAttempts`. This registers `OutboxRecovery` for the same owner and worker. `MaxDeliveryAge` defaults to one day. Both settings can be supplied in the `Outbox` configuration section. Without the attempt limit, existing stores continue to use `RetryDelay`.

See the [outbox guide](../Late4dTrain.Route66.Outbox/README.md) for enlistment, duplicate handling, guarantees and manual operations.
