# Register the Route66 outbox with Microsoft DI

Install `Late4dTrain.Route66.Outbox.Extensions.Microsoft.DependencyInjection` for the in-memory store or a custom provider. A database provider also references this registration package. Import `Late4dTrain.Route66.DependencyInjection`. Register the application's handlers and routes in the usual way.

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

Select one store for the service collection. The in-memory implementation is local to the process and cannot enlist database writes. Omit `For<T>()` to select all ordinary incoming command and event contracts. Use disjoint explicit selections if both features run in the same provider. Queries always bypass this boundary.

- Use `UseStore(instance)` for a borrowed store or `UseStore<TStore>()` and `UseStore(provider => new MyStore(...))` for a container-owned singleton.
- For configured providers, pass the `Route66` section to `AddRoute66`. Provider methods without a connection argument bind `Outbox:Store`. Code can override provider options. Keep secrets outside configuration files in source control. Explicit connection overloads configure the store in code.
- Chain `.EnsureCreated()` to opt into lazy provisioning on the first delivery or worker pass. The host runs batch dispatch and cleanup. Initializing Route66 objects never creates business tables.
- A provider can register `options.AddSession<TSession, TProxy>()`. Its scoped proxy injects `IOutboxSessionAccessor` and calls `GetRequired<TSession>()` from its property getters only during a callback. The transaction implements the session interface. Route66 controls disposal.

See the [outbox guide](../Late4dTrain.Route66.Outbox/README.md) for enlistment, duplicate handling, guarantees and manual operations.
