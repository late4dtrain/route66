# Register the Route66 inbox with Microsoft DI

For the in-memory store or a custom provider, [add a reference](../../README.md#installing) to `Late4dTrain.Route66.Inbox.Extensions.Microsoft.DependencyInjection`. Each database provider already references this registration package. Import `Late4dTrain.Route66.DependencyInjection` and register your handlers and routes.

```csharp
services.AddRoute66(routes =>
{
    routes.UseInbox(options =>
    {
        options.For<AcceptOrder>();
        options.UseInMemoryStore();
    });
});
```

Select one store for the service collection. The in-memory implementation is local to the process and cannot enlist database writes. With no handler filters, the default policy covers all ordinary commands and events. Use `For<T>("order-board")` for one event on a named receiver, or `ForEndpoint("order-board")` for every event there. Use [disjoint handler selections](../Late4dTrain.Route66.Inbox/README.md#isolate-event-subscribers) if both features run in the same provider. Queries always bypass this boundary.

To catch up aged receipts, set `options.Cleanup = new CleanupOptions { PageSize = 250, MaxPages = 4, TimeBudget = TimeSpan.FromSeconds(2) };` or bind `Route66:Inbox:Cleanup`. The [cleanup budgets](../../README.md#receipt-cleanup) apply to the hosted worker. Manual `PurgeAsync` returns one page using `BatchSize`.

- Use `UseStore(instance)` for a borrowed store or `UseStore<TStore>()` and `UseStore(provider => new MyStore(...))` for a container-owned singleton.
- For [configuration binding](../../README.md#store-registration-and-configuration), pass the `Route66` section to `AddRoute66`. Provider methods without a connection argument bind `Inbox:Store`. Code can override provider options. Keep secrets outside configuration files in source control. Explicit connection overloads configure the store in code.
- Chain `.EnsureCreated()` to opt into lazy provisioning on the first delivery or worker pass. The host runs bounded receipt cleanup. Initializing Route66 objects never creates business tables.
- A provider can register `options.AddSession<TSession, TProxy>()`. Its scoped proxy injects `IInboxSessionAccessor` and calls `GetRequired<TSession>()` from its property getters only during a callback. The transaction implements the session interface. Route66 controls disposal.

See the [inbox guide](../Late4dTrain.Route66.Inbox/README.md) for enlistment, duplicate handling, guarantees and manual operations.
