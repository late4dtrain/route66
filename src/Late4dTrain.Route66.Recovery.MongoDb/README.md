# MongoDB broker recovery

Add `Late4dTrain.Route66.Recovery.MongoDb` and the broker registration package to the consuming application. Import `Late4dTrain.Route66.DependencyInjection`. This example assumes an application database instance and a receiver configured with [durable retry](../Late4dTrain.Route66.Recovery/README.md#configure-a-consumer).

```csharp
routes.Source = new Uri("urn:shop:projection");
routes.UseRecovery(options =>
{
    options.UseMongoDbStore(database);
    options.Policy.EnsureCreated = true;
});
```

Supply an application-owned `IMongoDatabase` on a replica set with majority acknowledgements. The provider uses primary majority reads, majority writes and a binary ID per delivery. Claims and checkpoints use a single atomic document write. Indexes use simple collation and setup runs outside handler transactions. The application owns the client and database.

The default collection is `route66_recovery`. Use the optional second argument to choose a different collection. For least-privilege deployments, run `IRecoveryStore.InitializeAsync(token)` during provisioning and leave `EnsureCreated` off in the worker. Repeating setup preserves stored work.

Index scans read metadata by owner, status, availability and key. The worker loads the selected payload separately, compares the revision, then releases the database before invoking the handler. A pending record has a UTC due time. A leased record has an expiry and a new revision. Quarantined records remain until an operator intervenes. Cleanup removes only expired completed markers.

For [endpoint inspection](../Late4dTrain.Route66.Recovery/README.md#inspect-a-single-endpoint), the initial collection uses the `endpoint` field and the `recovery_scope` index on owner, endpoint, status and key with simple collation. The unique `recovery_page` index on owner and key prevents a second document with an inconsistent binary ID from hiding a valid entry. The dispatcher supplies the endpoint on every write. The provider filters before limiting the page and checks scope and revision again before loading a selected document. Provision a fresh store for this schema. Setup never rewrites prior development layouts.

The optional [work observation](../Late4dTrain.Route66.Recovery/README.md#observing-the-recovery-worker) filters by owner, status and availability. It streams only binary IDs, keys, statuses and times in batches of 256. Each ID must match the stored owner and key, just as it must in the worker scan. A damaged index cannot inflate another owner's backlog. Future retries and unexpired completion markers are excluded. Measure the query cost for the expected backlog before configuring a poll interval.

Keep all replicas on the same store and synchronise their clocks. Restrict access to the stored documents, which contain original broker messages. Follow the [recovery runbook](../Late4dTrain.Route66.Recovery/README.md#recovery-runbook) for blocked endpoints, duplicate effects and replay.
