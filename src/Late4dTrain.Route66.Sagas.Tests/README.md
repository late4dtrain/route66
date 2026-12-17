# Route66 saga tests

[Key format tests](SagaKeyFormatTests.cs) cover subsecond timestamps, cultures, time zones and duplicate starts. [Terminal redelivery](SagaTerminalRedeliveryTests.cs) rehearses restarting with a rekeyed pending record. The [shared contract](SagaStateStoreContractTests.cs) checks pairs of similar saga names and keys across all providers, including SQL Server's exact layout. [PostgreSQL limit tests](PostgreSqlSagaStoreLimitTests.cs) cover supplementary characters and excess spaces without connecting to a server. [SQL migration tests](SqlServerSagaMigrationTests.cs) provision disposable tables, reproduce the legacy collation collision, check dry-run counts, reject unsafe index settings and mappings, and redeliver a pending terminal message after a verified copy. These integration tests require permission to recreate a test table's primary key and add a table-level extended property.

[Registration lifetime](SagaRegistrationLifetimeTests.cs) protects the validated saga name and checks code overrides across mapping contributions. [Generic replay](SagaGenericReplayTests.cs) checks that a generic argument's assembly version can differ while the message still matches its registered route. [SQL Server write tests](SqlServerSagaWriteTests.cs) verify row counts with `NOCOUNT` and quoted schema objects. The shared [store contract](SagaStateStoreContractTests.cs) rejects empty and wildcard versions for updates and deletes.

[SagaTests](SagaTests.cs) exercises the [saga runtime](../Late4dTrain.Route66.Sagas/README.md) with an in-memory store. It covers `context.Finish()`, `context.Cancel()`, automatic end and cancel handlers, retries after conflicting saves and duplicate delivery. It also checks that two broker producers can reuse a message ID. The cancellation scenarios check that a failed send leaves the last event available for retry with no live saga state.

[Outgoing message tests](SagaOutgoingMessageTests.cs) check that a cancelled call or missing route fails before the saga saves or delivers messages. A custom router without `IOutgoingRouteCatalog` can run state-only steps. The tests verify that a rejected send or publish leaves the saved record unchanged and another state-only step can still commit.

[Direct outbox tests](SagaDirectOutboxTests.cs) cover handlers that call back into a saga while its messages are being delivered. [Resender tests](SagaUnsentMessageResenderTests.cs) check that repeated failures cannot block later messages, concurrent changes survive and cancellation stops a sweep.

[Terminal redelivery](SagaTerminalRedeliveryTests.cs) checks duplicate starts while the final event is pending. [Instance retries](SagaInstanceRetryTests.cs) exercise key reuse during a conflict and histories stored as arrays of delivery keys. [Outbox ownership](SagaOutboxOwnershipTests.cs) exercises recovery by another replica and isolation between applications sharing a store.

[Recovery order](SagaRecoveryPrefixTests.cs) checks that a duplicate can resend only matching messages at the front of the queue, preserves work appended by reentrant Direct callbacks, and leaves messages without a clear input identity to the resender.

Other suites cover [registration](SagaRegistrationTests.cs), [definition collisions](SagaDefinitionRegistrationTests.cs), [configuration](SagaConfigurationTests.cs), [schema setup](SagaStoreEnsureCreatedTests.cs), [logs](SagaLoggingTests.cs) and [metrics](SagaMetricsTests.cs).

[Handler retry tests](SagaRecoverabilityTests.cs) verify instance replacement, state and outbox isolation, and event replay after `Finish()` and `Cancel()`.

The [inbox test project](../Late4dTrain.Route66.Inbox.Tests/README.md#coverage) checks recovery behind both receipt types. [Shared event tests](../Late4dTrain.Route66.Inbox.Tests/MixedSubscriberReceiptTests.cs) cover active and terminal sagas. [Receipt recovery](../Late4dTrain.Route66.Inbox.Tests/SagaReceiptRecoveryTests.cs) checks replacement safety, registration order and decorated keys. [Saga-only cache tests](../Late4dTrain.Route66.Inbox.Tests/SagaOnlyCacheTests.cs) verify that a hit can recover a pending send without restarting the saga. [Decorator tests](../Late4dTrain.Route66.Outbox.Tests/DecoratedSagaOutboxTests.cs) check that saga commands and events survive rollback of the surrounding handler transaction.

The shared store contracts include escaped and reordered receipt fields. In-memory, PostgreSQL and Azure Tables cases also verify that matching text in a payload or later envelope does not trigger a reload. The [Azure paging fixture](Fixtures/AzurePendingPagesFixture.cs) creates a dedicated table, seeds 1,002 pending rows in batches, checks terminal records with and without `InputReceipt` across page boundaries and deletes the table on disposal.

## Run locally

From the repository root with the .NET 10 SDK, run the runtime and in-memory store tests without contacting a database.

```sh
dotnet test src/Late4dTrain.Route66.Sagas.Tests --filter 'FullyQualifiedName~.SagaTests.|FullyQualifiedName~.InMemorySaga|FullyQualifiedName~.SagaDirectOutboxTests.|FullyQualifiedName~.SagaUnsentMessageResenderTests.'
```

To run every component test without requiring database settings, filter out the integration category. [Store ownership](SagaStoreOwnershipTests.cs) covers borrowed and owned stores, settings conflicts and mapping-only contributions. [Provider options](SagaProviderOptionsTests.cs) checks configuration snapshots, naming limits, connection cleanup and borrowed MongoDB clients.

```sh
dotnet test src/Late4dTrain.Route66.Sagas.Tests --configuration Release --filter "Category!=Integration"
```

## Test durable stores

Set only the relevant environment variable privately and run `dotnet test src/Late4dTrain.Route66.Sagas.Tests --configuration Release`. An empty value can still enable a fixture. The [store fixtures](Fixtures/DurableSagaStateStoreFixtures.cs) skip providers whose variables are absent. Use disposable test infrastructure. The tests write data and create schema objects that can remain after the run.

| Store | Environment variable | Resources used |
|---|---|---|
| [SQL Server](../Late4dTrain.Route66.Sagas.SqlServer/README.md) | `ROUTE66_SQLSERVER_CONNECTION_STRING` | `dbo.Route66Sagas` and fresh schemas, tables and indexes |
| [PostgreSQL](../Late4dTrain.Route66.Sagas.PostgreSql/README.md) | `ROUTE66_POSTGRESQL_CONNECTION_STRING` | `public.route66_sagas` and fresh schemas, tables and indexes |
| [MongoDB](../Late4dTrain.Route66.Sagas.MongoDb/README.md) | `ROUTE66_MONGODB_CONNECTION_STRING` | `route66_tests`, fresh databases, collections and indexes |
| [Azure Table Storage or Azurite](../Late4dTrain.Route66.Sagas.AzureTableStorage/README.md) | `ROUTE66_AZURE_TABLES_CONNECTION_STRING` | `Route66SagasTests` and fresh tables |

[Store contract tests](SagaStateStoreContractTests.cs) check that stale updates and deletes cannot affect a replacement saga under the same key. They also cover pending messages without live state, the cutoff for resending and the built-in stores' pending-delivery lookup by saga name and receipt, including batches without `InputReceipt` and cancellation. [SQL Server write tests](SqlServerSagaWriteTests.cs) cover suppressed row counts and quoted object names. [Schema tests](SagaStoreSchemaTests.cs) call `EnsureCreatedAsync` twice to check that existing data survives. [MongoDB index tests](MongoDbSagaStoreIndexTests.cs) compare filters locally and use a real server to inspect the query plan.

### Local containers

Use a separate disposable container per provider, bind ports to loopback and pass test credentials through private environment variables. The following configurations exercised the suite locally.

| Provider | Container image | Before running the tests |
|---|---|---|
| PostgreSQL | `postgres:17` | Create an isolated database using `POSTGRES_DB` and a user with permission to create schemas and tables. Wait for `pg_isready`. |
| SQL Server | `mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04` | Review the image licence. After server startup, create a test database with permission to create schemas, tables and indexes. |
| MongoDB | `mongo:7` | Wait for the server to accept commands. A root user created by the image authenticates against `admin`. The fixtures also need access to newly named databases. |
| Azure Tables | `mcr.microsoft.com/azure-storage/azurite:3.37.0` | Run the table service on container port 10002. For a custom account, provide `AZURITE_ACCOUNTS` privately and include the account name in the path of the local `TableEndpoint`. Use the published host port. |

Check the test output for skipped cases. Leaving a provider variable unset skips that provider even when its container is running. Stop and remove only the disposable instances you started for the run.
