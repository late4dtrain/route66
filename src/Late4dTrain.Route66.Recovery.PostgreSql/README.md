# PostgreSQL broker recovery

Add `Late4dTrain.Route66.Recovery.PostgreSql` and the broker registration package to the consuming application. Import `Late4dTrain.Route66.DependencyInjection`. This example assumes a database setting from private configuration and a receiver configured with [durable retry](../Late4dTrain.Route66.Recovery/README.md#configure-a-consumer).

```csharp
routes.Source = new Uri("urn:shop:projection");
routes.UseRecovery(options =>
{
    options.UsePostgreSqlStore(database);
    options.Policy.EnsureCreated = true;
});
```

Use a database with permission to create a table and index in `public` during provisioning. Setup takes an advisory transaction lock. The primary key and cursor use the deterministic `C` collation. Conflicting inserts leave the existing delivery unchanged.

The default table is `route66_recovery`. Use the optional second argument to choose a different table name of up to 48 ASCII letters, digits or underscores. For least-privilege deployments, run `IRecoveryStore.InitializeAsync(token)` during provisioning and leave `EnsureCreated` off in the worker. Repeating setup preserves stored work.

Index scans read metadata by owner, status, availability and key. The worker loads the selected payload separately, compares the revision, then releases the database before invoking the handler. A pending record has a UTC due time. A leased record has an expiry and a new revision. Quarantined records remain until an operator intervenes. Cleanup removes only expired completed markers.

Keep all replicas on the same store and synchronise their clocks. Restrict access to the stored documents, which contain original broker messages. Follow the [recovery runbook](../Late4dTrain.Route66.Recovery/README.md#recovery-runbook) for blocked endpoints, duplicate effects and replay.
