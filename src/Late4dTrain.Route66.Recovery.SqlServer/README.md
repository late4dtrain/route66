# SQL Server broker recovery

Add `Late4dTrain.Route66.Recovery.SqlServer` and the broker registration package to the consuming application. Import `Late4dTrain.Route66.DependencyInjection`. This example assumes a database setting from private configuration and a receiver configured with [durable retry](../Late4dTrain.Route66.Recovery/README.md#configure-a-consumer).

```csharp
routes.Source = new Uri("urn:shop:projection");
routes.UseRecovery(options =>
{
    options.UseSqlServerStore(database);
    options.Policy.EnsureCreated = true;
});
```

For token-based authentication, pass a `Func<Microsoft.Data.SqlClient.SqlConnection>` to `options.UseSqlServerStore(connectionFactory)` or `new SqlServerRecoveryStore(connectionFactory)`. Return a fresh, closed connection on every call. The store opens and disposes each connection. When using `AccessTokenCallback`, reuse the same callback for connections that share an identity and connection pool.

Provision in `dbo` with table and index permissions and permission to take an application lock. The binary collation keeps key comparisons exact. Conditional inserts serialize on the primary key. The provider reads `@@ROWCOUNT` even when `NOCOUNT` is enabled.

The default table is `route66_recovery`. Use the optional second argument to choose a different table name of up to 48 ASCII letters, digits or underscores. For least-privilege deployments, run `IRecoveryStore.InitializeAsync(token)` during provisioning and leave `EnsureCreated` off in the worker. Repeating setup preserves stored work.

Index scans read metadata by owner, status, availability and key. The worker loads the selected payload separately, compares the revision, then releases the database before invoking the handler. A pending record has a UTC due time. A leased record has an expiry and a new revision. Quarantined records remain until an operator intervenes. Cleanup removes only expired completed markers.

For [endpoint inspection](../Late4dTrain.Route66.Recovery/README.md#inspect-a-single-endpoint), the initial schema includes `endpoint_id` and a `<table>_scope` index on owner, endpoint, status and key covering revision and availability. The dispatcher supplies the endpoint on every write. The provider filters before limiting the page and checks scope and revision again before loading a selected document. Provision a fresh store for this schema. Setup never rewrites prior development layouts.

Keep all replicas on the same store and synchronise their clocks. Restrict access to the stored documents, which contain original broker messages. Follow the [recovery runbook](../Late4dTrain.Route66.Recovery/README.md#recovery-runbook) for blocked endpoints, duplicate effects and replay.
