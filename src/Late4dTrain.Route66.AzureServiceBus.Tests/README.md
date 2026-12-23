# Route66 Azure Service Bus tests

[Registration snapshots](ServiceBusOptionsSnapshotTests.cs) exercise deferred router and provisioning resolution after the original options change. These checks require no broker.

The [Service Bus transport](../Late4dTrain.Route66.AzureServiceBus/README.md) tests use fakes for [entity creation](ServiceBusEntityCreationTests.cs), [message settlement](ServiceBusReceiveTests.cs), [queries](ServiceBusQueryTests.cs), [scheduling](ServiceBusTransportTests.cs) and [routing alongside Direct](MixedTransportRoutingTests.cs). They also check configuration, handler registration, logs and traces.

The receive tests use a recording receiver to check that local retries keep the incoming message ID and settle one delivery exactly once. A successful retry completes it. Exhaustion dead-letters it with the handler failure by default, or abandons it under `TransportDefault`. Explicit permanent rejection bypasses retries.

[Lifecycle tests](ServiceBusReceiverLifecycleTests.cs) simulate lock loss, cancelled settlement, pressure cooldown and restart, overlap between pause and stop, a broken required handler factory and transient processor errors. They check separate processing and settlement results.

[Capacity tests](ServiceBusCapacityTests.cs) check frozen prefetch and admission settings, circuit classification and permit release. [Batch tests](ServiceBusBatchTests.cs) use SDK batch doubles to check grouping, preflight, telemetry, cancellation and partial progress.

[Durable settlement tests](ServiceBusRecoveryTests.cs) check delayed handoff, a repeated broker delivery, explicit rejection, oversized messages, configuration and uncertain settlements. [Dead-letter import tests](ServiceBusRecoveryNamespaceTests.cs) run against both a queue and a topic subscription. They interrupt a confirmed store response, import again and verify one quarantine, one resume and one delivery under the original message ID. These tests use an isolated in-memory recovery store.

[Endpoint tests](ServiceBusEndpointTests.cs) cover named handler registration, routing conflicts and broker metadata. The [live scenario](ServiceBusEndpointNamespaceTests.cs) provisions two session subscriptions, publishes old and current wire names, and checks subject selection, ordering and message identity.

## Run locally

From the repository root with the .NET 10 SDK, exclude the namespace tests to run without Azure credentials, even if a connection string is already set.

```sh
dotnet test src/Late4dTrain.Route66.AzureServiceBus.Tests --filter 'Category!=Integration'
```

## Test a namespace

[ServiceBusNamespaceTests](ServiceBusNamespaceTests.cs) verifies batch delivery under the original command IDs, subscription filtering and successful and failed queries across applications. It uses a session-enabled answer queue. The lock-loss test creates a queue with a five-second lock and waits for redelivery before trying to complete the original delivery.

For local tests, set `ROUTE66_SERVICEBUS_CONNECTION_STRING` privately for a simulator or dedicated Standard namespace with Manage rights. The fixtures create and delete queues and topics named `route66-tests-<guid>` or `route66-board-<guid>`. Check for leftovers if a run is interrupted.

```sh
dotnet test src/Late4dTrain.Route66.AzureServiceBus.Tests --filter 'Category=Integration'
```

Omit the filter for the full project. The [namespace theory](Fixtures/ServiceBusNamespaceTheoryAttribute.cs) skips integration tests when no profile is configured. A partial live profile or mixing the two authentication modes fails the tests.

## Live managed identities

The [live launcher](../../.github/scripts/run_live_tests.py) runs [namespace setup](ServiceBusIdentityTests.cs) in a separate process with a short-lived entity-management credential for the disposable namespace. Setup runs `EnsureCreated` and verifies the subscription filter and session queue settings. The full suite receives only the sender and receiver credential for that namespace. It verifies that queue creation is denied and exercises delivery using the entities created by setup. The processes agree on entity names because the namespace belongs to a single run. Teardown removes the entire namespace.

## Test against a local simulator

The simulator fixtures use one setting for both the messaging client and the administration client. A compatible simulator needs to create and delete entities, filter subscriptions, support sessions on the answer queue and support native dead-letter subqueues for queues and subscriptions. A simulator that only accepts preconfigured queues cannot run the entire suite.

For a local simulator exposing AMQP over TLS on port 5671 and HTTPS administration on 443, use its namespace-level .NET client profile for `localhost` and ensure the test process trusts the local development certificate. Supply the value through `ROUTE66_SERVICEBUS_CONNECTION_STRING` and run the namespace filter above. A dashboard health check alone does not verify messaging. Check that all namespace scenarios ran and passed, including redelivery on lock expiry.

If RabbitMQ is running on the same machine, use a separate published host port for RabbitMQ when the simulator already occupies 5672.
