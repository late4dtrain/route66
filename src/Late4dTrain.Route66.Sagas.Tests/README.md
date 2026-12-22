# Route66 saga tests

[Mixed receipt deferral](../Late4dTrain.Route66.Inbox.Tests/SagaDeferralTests.cs) covers an early payment arriving before its order. Both ordinary receipt policies release their reservation on deferral. A replay commits only after the order exists.

[Durable recovery tests](SagaDurableRecoveryTests.cs) use a controllable clock to cover replays after restart, single-message checkpoints, blocked pages, conditional resume, completion markers and competing leases. The [store contract](SagaStateStoreContractTests.cs) verifies that each provider preserves deadlines down to the tick and pages only eligible records. The Azure Tables suite rejects an oversized history update and verifies the original entity survives.

[Deadline recovery tests](SagaDeadlineRecoveryTests.cs) cover mapping and conversion failures, retry budgets, lease renewal, competing writes, timeout, context closure and throwing metric listeners. The shared provider contract exercises timer quarantine, conditional resume by competing workers, stable delivery identity and expiry of the operator audit.

[Paging tests](SagaPagingTests.cs) count candidate keys, full-record reads, physical pages and peak buffering. They exercise sparse ownership, blocked sends, empty service pages, opaque continuations, name rotation, restart, replacement between reads, synchronous stalls and ignored cancellation. Each built-in store runs the same keyset paging contract, including deletion and reinsertion at the cursor. Provider tests cover [noncanonical Table row keys](Fixtures/AzurePendingPagesFixture.cs), [incomplete SQL Server binary keys](SqlServerSagaIdentityTests.cs) and [unreadable MongoDB fields](Fixtures/MongoDbSagaStoreIndexFixture.cs).

[Key format tests](SagaKeyFormatTests.cs) cover tick precision by default, culture independence, time zones and duplicate starts. The [shared contract](SagaStateStoreContractTests.cs) checks similar saga names and keys across all providers. [PostgreSQL limit tests](PostgreSqlSagaStoreLimitTests.cs) cover supplementary characters and excess spaces without a database. [SQL Server identity tests](SqlServerSagaIdentityTests.cs) verify exact keys after repeat setup, reject unsafe primary key settings and deliver pending work after a restart. Use a disposable database with permission to create and drop tables and modify a test index.

[Registration lifetime](SagaRegistrationLifetimeTests.cs) protects the validated saga name and checks code overrides across mapping contributions. [Generic replay](SagaGenericReplayTests.cs) checks that a generic argument's assembly version can differ while the message still matches its registered route. [SQL Server write tests](SqlServerSagaWriteTests.cs) verify row counts with `NOCOUNT` and quoted schema objects. The shared [store contract](SagaStateStoreContractTests.cs) rejects empty and wildcard versions for updates and deletes.

[SagaTests](SagaTests.cs) exercises the [saga runtime](../Late4dTrain.Route66.Sagas/README.md) with an in-memory store. It covers `context.Finish()`, `context.Cancel()`, automatic end and cancel handlers, retries after conflicting saves and duplicate delivery. It also checks that two broker producers can reuse a message ID. The cancellation scenarios check that a failed send leaves the last event available for retry with no live saga state.

[Outgoing message tests](SagaOutgoingMessageTests.cs) check that a cancelled call or missing route fails before the saga saves or delivers messages. A custom router without `IOutgoingRouteCatalog` can run state-only steps. The tests verify that a rejected send or publish leaves the saved record unchanged and another state-only step can still commit.

[Direct outbox tests](SagaDirectOutboxTests.cs) cover handlers that call back into a saga while its messages are being delivered. [Resender tests](SagaUnsentMessageResenderTests.cs) check that repeated failures cannot block later messages, concurrent changes survive and cancellation stops a sweep.

[Terminal redelivery](SagaTerminalRedeliveryTests.cs) checks duplicate starts while the final event is pending. [Instance retries](SagaInstanceRetryTests.cs) exercise key reuse during a conflict and rejection of missing or malformed instance history. [Outbox ownership](SagaOutboxOwnershipTests.cs) exercises recovery by another replica, isolation between applications sharing a store and rejection of incomplete envelopes before a sweep sends the first message.

[Recovery order](SagaRecoveryPrefixTests.cs) checks that a duplicate resends only matching messages at the front of the queue and preserves work appended by reentrant Direct callbacks. It also checks that a Direct ID matching a broker cache key cannot suppress a distinct delivery and that a missing correlation ID prevents saving an incomplete batch.

Other suites cover [registration](SagaRegistrationTests.cs), [definition collisions](SagaDefinitionRegistrationTests.cs), [configuration](SagaConfigurationTests.cs), [schema setup](SagaStoreEnsureCreatedTests.cs), [logs](SagaLoggingTests.cs) and [metrics](SagaMetricsTests.cs).

[Handler retry tests](SagaRecoverabilityTests.cs) verify instance replacement, state and outbox isolation, and event replay after `Finish()` and `Cancel()`.

The [inbox test project](../Late4dTrain.Route66.Inbox.Tests/README.md#coverage) checks recovery behind both receipt types. [Shared event tests](../Late4dTrain.Route66.Inbox.Tests/MixedSubscriberReceiptTests.cs) cover active and terminal sagas. [Receipt recovery](../Late4dTrain.Route66.Inbox.Tests/SagaReceiptRecoveryTests.cs) checks replacement safety, registration order and decorated keys. [Saga-only cache tests](../Late4dTrain.Route66.Inbox.Tests/SagaOnlyCacheTests.cs) verify that a hit can recover a pending send without restarting the saga. [Decorator tests](../Late4dTrain.Route66.Outbox.Tests/DecoratedSagaOutboxTests.cs) check that saga commands and events survive rollback of the surrounding handler transaction.

The shared store contracts check escaped and reordered receipt fields across all providers. Only the first pending envelope's `InputReceipt` can match. A missing or null receipt, a match in a message body or a later envelope cannot trigger a reload. The [Azure paging fixture](Fixtures/AzurePendingPagesFixture.cs) creates a dedicated table, seeds 1,002 pending rows in batches and checks that lookup crosses page boundaries and excludes incomplete records. It deletes the table on disposal.

[Endpoint tests](SagaEndpointTests.cs) verify keyed handlers, independent histories across replicas and protection against reusing another endpoint's state. [State migrations](SagaStateMigrationTests.cs) exercise competing updates, failed conversions, rollback and unknown versions. [Contract tests](SagaContractTests.cs) use a [previous-format fixture](Fixtures/Snapshots/phase3-pending.json) for generic type upgrades. The shared store contract replays a pending terminal event across a CLR rename while preserving the saved identity and event attributes.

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

The managed-identity workflow supplies the [Table fixtures](Fixtures/AzureTableTestSettings.cs) with a run-specific HTTPS endpoint and a short-lived Table data credential. The same credential is used for the store, schema checks and paging observer. The live profile rejects an ambient storage connection string. [Credential tests](AzureTableCredentialTests.cs) exercise registration, mode conflicts, endpoint validation and data scope offline.

[Store contract tests](SagaStateStoreContractTests.cs) check that stale updates and deletes cannot affect a replacement saga under the same key. They also cover pending messages without live state, the cutoff for resending and the built-in stores' pending-delivery lookup by saga name and receipt, including cancellation and rejection of batches without `InputReceipt`. [SQL Server write tests](SqlServerSagaWriteTests.cs) cover suppressed row counts and quoted object names. [Schema tests](SagaStoreSchemaTests.cs) call `EnsureCreatedAsync` twice to check that existing data survives. [MongoDB index tests](MongoDbSagaStoreIndexTests.cs) compare filters locally. On a real server, they create and drop a test collection, inspect the query plan and verify that an array containing a string cannot block a valid pending message.

### Local containers

Use a separate disposable container per provider, bind ports to loopback and pass test credentials through private environment variables. The following configurations exercised the suite locally.

| Provider | Container image | Before running the tests |
|---|---|---|
| PostgreSQL | `postgres:17` | Create an isolated database using `POSTGRES_DB` and a user with permission to create schemas and tables. Wait for `pg_isready`. |
| SQL Server | `mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04` | Review the image licence. After server startup, create a test database with permission to create schemas, tables and indexes. |
| MongoDB | `mongo:7` | Wait for the server to accept commands. A root user created by the image authenticates against `admin`. The fixtures also need access to newly named databases. |
| Azure Tables | `mcr.microsoft.com/azure-storage/azurite:3.37.0` | Run the table service on container port 10002. For a custom account, provide `AZURITE_ACCOUNTS` privately and include the account name in the path of the local `TableEndpoint`. Use the published host port. |

Check the test output for skipped cases. Leaving a provider variable unset skips that provider even when its container is running. Stop and remove only the disposable instances you started for the run.
