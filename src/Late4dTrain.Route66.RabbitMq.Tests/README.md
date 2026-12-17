# Route66 RabbitMQ tests

[Registration snapshots](RabbitMqOptionsSnapshotTests.cs) verify that retained options and binding builders cannot change registered queries or topology. These checks require no broker.

The [RabbitMQ transport](../Late4dTrain.Route66.RabbitMq/README.md) tests cover [message properties and scheduling](RabbitMqTransportTests.cs), [queue declarations and bindings](RabbitMqEntityCreationTests.cs), [query registration](RabbitMqQueryRegistrationTests.cs) and [routing alongside Direct](MixedTransportRoutingTests.cs) without a running broker.

[Channel lifecycle tests](RabbitMqChannelLifecycleTests.cs) use a fake client to check concurrency limits, independent prefetch, settlement failures and protected redelivery after a lost acknowledgement. A controllable clock drives resubscription, SDK recovery, overload pauses and explicit stop races.

[Publisher tests](RabbitMqChannelLifecycleTests.Publishing.cs) hold creation and confirmation open to check exclusive leases, bounded shutdown, invalidation on recovery and handling of late results. They also cover admission before serialization, batch byte limits, individual outcomes, send metrics and resource cleanup with a faulty metrics listener. The [live batch test](RabbitMqBrokerTests.cs) checks a mandatory return followed by successful delivery after the binding is restored.

[Receive tests](RabbitMqReceiveTests.cs) exercise local retries within one broker delivery. The recorded channel must see exactly one acknowledgement after recovery or one rejection after exhaustion. The tests check the requeue flag for both exhaustion actions, permanent rejection and the default behaviour without a policy.

[Durable settlement tests](RabbitMqRecoveryTests.cs) check delayed handoff, a repeated broker delivery, explicit rejection, oversized messages, configuration and uncertain settlements. [Broker recovery tests](RabbitMqRecoveryBrokerTests.cs) close the original receiver after a transient failure and check that a fresh dispatcher retries the projection when due. A second queue bound to the exchange verifies that the event was published only once. Dead-letter imports run against both a preconfigured queue and a custom queue provisioned by `EnsureCreated()`. Each scenario interrupts a confirmed store response, imports again and verifies one quarantine, one resume and one delivery under the original message ID. These tests use an isolated in-memory recovery store.

[Endpoint tests](RabbitMqEndpointTests.cs) cover named handler registration, routing conflicts and broker metadata. The [live scenario](RabbitMqEndpointBrokerTests.cs) checks version-specific bindings, independent subscribers, a delayed predecessor and duplicate sequence handling.

## Run locally

From the repository root with the .NET 10 SDK, exclude both the broker test classes and the live trace in [RabbitMqTelemetryTests](RabbitMqTelemetryTests.cs). This works even if a broker is configured.

```sh
dotnet test src/Late4dTrain.Route66.RabbitMq.Tests --filter 'FullyQualifiedName!~BrokerTests&FullyQualifiedName!~ThroughTheBroker'
```

## Test a broker

Set `ROUTE66_RABBITMQ_CONNECTION_STRING` privately for an isolated virtual host. The fixtures declare, bind, use and remove test queues and exchanges. The [delayed delivery test](RabbitMqBrokerTests.cs) requires RabbitMQ 4.4 or later with quorum queues.

```sh
dotnet test src/Late4dTrain.Route66.RabbitMq.Tests --filter 'FullyQualifiedName~BrokerTests|FullyQualifiedName~ThroughTheBroker'
```

The broker tests exercise actual delivery, [redelivery and dead-lettering](RabbitMqReceiveBrokerTests.cs), [Direct Reply-to](RabbitMqQueryBrokerTests.cs), logging and tracing. Omit the filter to run the full project. The [broker theory](Fixtures/RabbitMqBrokerTheoryAttribute.cs) skips live tests when the variable is missing or blank.

In the receive fixture, a failing handler without a policy reaches the quorum queue's delivery limit after three attempts. With one local retry and the default exhaustion action, the dead-letter queue receives the message after two handler attempts.

The broker cancellation test deletes and recreates its own isolated test queue while the consumer is active. The channel shutdown test closes the application's receiving connection with the queue still present. Both wait for exactly one replacement consumer, then send a probe command to verify processing and acknowledgement.

The [producer replay test](RabbitMqProducerBrokerTests.cs) loses the first outbox checkpoint after RabbitMQ confirms a publish. A second service provider reclaims the expired lease. An audit queue sees the same message ID twice, while a consumer with outbox receipts acknowledges both deliveries and processes the order once. The test uses an in-memory store shared across publisher instances to control lease expiry.
