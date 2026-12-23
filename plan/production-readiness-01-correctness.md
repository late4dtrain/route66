# Phase 1 of 6 — Correctness and delivery safeguards

**Implementation reviewed and verified locally · 17 December 2026 · Based on `main` at `7fb1275` after [PR #46](https://github.com/late4dtrain/route66/pull/46)**

[Next · Reliable publishing](production-readiness-02-reliable-publishing.md)

## How the six phases fit together

| Phase | Outcome that the next phase can rely on |
| --- | --- |
| 1. Correctness | Distinct saga keys, validated routes and observable receivers. |
| [2. Reliable publishing](production-readiness-02-reliable-publishing.md) | Business writes, outgoing messages and schedules can commit together. |
| [3. Recoverability](production-readiness-03-recoverability.md) | Failed work can wait, resume and survive a restart with its original identity. |
| [4. Event architecture](production-readiness-04-event-architecture.md) | Independent subscribers can evolve contracts and recover separately. |
| [5. Operations](production-readiness-05-operations.md) | Operators can detect, diagnose and resolve an affected endpoint safely. |
| [6. Performance](production-readiness-06-performance.md) | Reproducible measurements establish capacity, latency and resource limits. |

The numbers give the recommended delivery order. Prepare provider contract fixtures, deployment checks and workload baselines in parallel. Before enabling a dependent feature, verify the relevant earlier acceptance criteria on the target providers.

## Objectives

Prevent one workflow from modifying another's state, detect missing mandatory consumers before receiving traffic, and make failed settlement and lost broker subscriptions visible. Retain zero-subscriber publishing for optional events. This phase supplies lifecycle and settlement observations for [Phase 5 operations](production-readiness-05-operations.md).

## Behaviour at the review baseline and risks

| Evidence | Consequence |
| --- | --- |
| [Saga key formatting](../src/Late4dTrain.Route66.Sagas/SagaDefinition.cs) formatted dates using the default invariant representation. | The review reproduced a collision. On 17 December 2026, 08:15:45.100 and 08:15:45.655 UTC both yielded `12/17/2026 08:15:45`. Looking up the second key returned the first record in memory. |
| [SQL Server saga store](../src/Late4dTrain.Route66.Sagas.SqlServer/SqlServerSagaStateStore.cs) used ordinary text equality for the primary key and individual operations. | On a case-insensitive database, `AbC` and `abc` could select the same saga. |
| [HandlerRunner](../src/Late4dTrain.Route66.Core/Handling/HandlerRunner.cs) permits empty subscriber lists. The [processor tests](../src/Late4dTrain.Route66.Core.Tests/ReceivedMessageProcessorTests.cs) expect success. | A broken deployment can acknowledge all the events on a required subscription. |
| [RabbitMqEventTransport](../src/Late4dTrain.Route66.RabbitMq/RabbitMqEventTransport.cs) publishes with `mandatory=false`. | An unbound exchange can accept a publish and let a durable dispatcher advance with no delivery. |
| [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq/RabbitMqReceiveLoop.cs) and [Service Bus](../src/Late4dTrain.Route66.AzureServiceBus/ServiceBusReceiveLoop.cs) settle outside the handler error block. RabbitMQ treats a non-null channel as started. | A failed acknowledgement can appear successful. A cancelled consumer can leave a running host unable to receive. |

## Dependencies and technical decisions

- Start from the [current package boundaries](../README.md#project-separation). Keep library targets at `netstandard2.1` and tests at `net10.0`. Keep receiver options independent of the saga storage contract. No new package is required for this phase.
- Keep key formatting in Sagas, configuration in saga DI and schema creation and validation in each provider. Use one initial schema per provider. Preserve `ISagaStateStore` and its opaque version contract.
- Carry required-handler policy as immutable per-receive-route data. Core sees a neutral delivery requirement. Transport DI owns its registration and host startup checks. Keep settlement and supervision inside each transport. Do not add optional feature references, provider selection, or assembly discovery to Core or shared DI.
- Preserve dispatch order for valid deliveries. Look up prior work, deserialize fresh input outside the transaction, reserve atomically, invoke callbacks, commit, dispose, then dispatch. Keep duplicate recovery, cache rules, cancellation precedence and the existing query reply boundary.

## Implementation checklist

### 1. Reproduce and isolate key collisions

- [x] Add a saga registration test with two starts and two continuations using the timestamps above. Exercise the public dispatch path and assert independent step counts and outgoing IDs.
- [x] Extend the [store contract fixture](../src/Late4dTrain.Route66.Sagas.Tests/Fixtures/SagaStateStoreContractFixture.cs) with paired names sharing one key and paired keys sharing one name. Cover case, trailing spaces, Unicode, escaped table keys, maximum lengths, stale versions, updates, deletes, pending lookup and resend scans. Use a disposable SQL Server database to check exact identity independently of its default collation.
- [x] Use [`SagaKeyFormat.Default`](../src/Late4dTrain.Route66.Sagas/SagaKeyFormat.cs) across lifecycle mappings. Preserve strings, format other business IDs invariantly and encode timestamps with tick precision. Require UTC `DateTime` values and normalise `DateTimeOffset` to its UTC instant. Use [SagaRegistration](../src/Late4dTrain.Route66.Sagas.Extensions.Microsoft.DependencyInjection/SagaRegistration.cs) to restrict a saga to one timestamp type.
- [x] Exercise the default and explicit formats under different cultures and time zones. Reject overlength results before any write. Verify duplicate starts still select the same instance when their intended key is identical.

### 2. Provision storage with exact identities

- [x] Implement exact SQL Server identity using bounded binary representations of the name and key, derived from the original UTF-16 values. Prove uniqueness and equality at the existing 200/250 code-unit limits across inserts, reads, updates, deletes and recovery. Retain readable columns, pending indexes, version checks and explicit affected-row checks. Inspect query plans for indexed lookups.
- [x] Provision exact binary keys on SQL Server and validate them on first use. Keep `EnsureCreated()` repeatable without rewriting records. Test the same identity cases in PostgreSQL, MongoDB, Azure Tables and memory. Document and detect provider settings that prevent exact comparisons.
- [x] Require an owner, instance ID and handled delivery list in saga history. Require an `InputReceipt` on each pending envelope. Verify that incomplete records cannot initiate delivery or be claimed by a new workflow.
- [x] Restart a store with a pending terminal send and redeliver the original input. Verify the message keeps its ID and the lifecycle step runs once.

### 3. Validate incoming event routes

- [x] Add opt-in `RequireHandler` before `.From(...)` for the [RabbitMQ](../src/Late4dTrain.Route66.RabbitMq.Extensions.Microsoft.DependencyInjection/RabbitMqReceiveRouteBuilder.cs) and [Service Bus](../src/Late4dTrain.Route66.AzureServiceBus.Extensions.Microsoft.DependencyInjection/ServiceBusReceiveRouteBuilder.cs) builders. Bind equivalent receive settings, reject contradictory entries for a single source and contract, and preserve options snapshots across repeated registrations.
- [x] Preflight each required closed event handler service against the final provider before that transport starts any consumer. Use service availability checks without constructing handlers or a temporary provider. Support late registrations, factories, decorators and saga adapters. Exclude keyed-only registrations from unkeyed checks. When availability cannot be established, fail strict startup with the endpoint and contract. Validate manually started loops too.
- [x] In [ReceivedMessageProcessor](../src/Late4dTrain.Route66.Core/Receiving/ReceivedMessageProcessor.cs) and the existing group resolution path, guard against an empty or invalid resolved set on fresh strict deliveries. Flag the route fault, pause intake and leave the delivery recoverable through normal transport failure settlement. Avoid recording success, writing a receipt or remembering a cache entry. Keep committed duplicate recovery intact. Count unhandled optional deliveries separately.
- [x] Preserve command and query exactly-one rules, optional inbound acknowledgements and Direct fan-out. Test handler registration order, scoped disposal, a null factory result, cancellation, unchanged cache behaviour and an incomplete receive declaration.

### 4. Detect missing broker destinations

- [x] Add an opt-in `RequireRoute` for RabbitMQ event routes in fluent and bound configuration. Propagate the flag through immediate and scheduled publishing and normal replay. Reuse [publisher confirmations and return tracking](../src/Late4dTrain.Route66.RabbitMq/RabbitMqConnection.cs). Surface the original return exception and keep the committed batch pending. Preserve mandatory command and query behaviour.
- [x] Define a deployment manifest of required exchanges, queues, bindings, topics, subscriptions and type filters. Compare it with provisioned resources in a read-only deployment step. Report missing or unverifiable destinations individually. Keep management permissions out of normal application startup. Preserve custom rules and existing infrastructure.
- [x] Test zero, one and two bindings, a missing required binding when another still matches, alternate exchanges, and incorrect Service Bus filters. A mandatory publish alone cannot prove delivery to every subscriber.

### 5. Report settlement independently

- [x] Wrap each existing settlement call exactly once. Track the attempted operation and outcome on the [Route66 meter](../src/Late4dTrain.Route66.Core/Diagnostics/Route66Metrics.cs). Use bounded outcomes such as succeeded, failed and cancelled. Record the local client call outcome without implying broker-side certainty.
- [x] Update [process telemetry](../src/Late4dTrain.Route66.Core/Diagnostics/MessageProcessTelemetry.cs) before disposal if settlement throws. Keep the original handling result available separately. Log successful settlement only after the call completes. Preserve failure propagation without a second settlement or another local handler invocation. Keep message IDs, raw exceptions and credentials out of metric dimensions.
- [x] Inject failures in acknowledgement, completion, requeue, abandon, rejection and dead-letter operations. Include cancellation, lost locks, failed query replies and success followed by failed settlement. Redeliver after a committed receipt and verify one business effect.

### 6. Supervise receivers

- [x] Expose an immutable receiver snapshot from each transport with endpoint identity, lifecycle state, last UTC transition and bounded cause. Use starting, active, paused, recovering, faulted, stopping and stopped. For Service Bus, distinguish processor lifecycle from transient SDK errors. An idle queue remains healthy.
- [x] Record a deliberate pause before detaching the consumer. Suppress automatic resubscription while paused. A pressure pause can resume when capacity returns. A pause caused by invalid registration requires a successful preflight. Stop takes precedence over either resume path. Test cancellation and stale callbacks racing a pause.
- [x] In RabbitMQ, observe consumer cancellation and channel shutdown. Serialize lifecycle transitions with start and stop. Tag callbacks by generation so old callbacks cannot restart or cancel a new consumer. Keep broker callbacks short and queue recovery work outside callback execution.
- [x] Coordinate with client connection recovery. Allow a bounded interval for SDK recovery and reuse a confirmed restored subscription. On confirmed loss, retire the previous channel, reopen with the configured prefetch and concurrency, and resubscribe once. If retirement cannot be confirmed, report a fault and avoid a competing consumer. Use cancellable backoff with jitter and a cap. Surface persistent topology errors as faulted. Stop must cancel pending recovery, drain in-flight handlers within the existing deadline and release resources once.
- [x] Extend [channel lifecycle tests](../src/Late4dTrain.Route66.RabbitMq.Tests/RabbitMqChannelLifecycleTests.cs) using a controllable clock. Cover duplicate notifications, connection recovery racing stop, stale callbacks, idle queues, explicit restart and failed resubscription. Document signals and production configuration in both transport guides and the saga provider guides.

## Acceptance criteria

| Scenario | Required result |
| --- | --- |
| Two distinct precise keys or case variants | Each workflow advances and terminates independently on every supported provider. |
| Repeated setup with pending work | Exact keys, current history and message identities survive. A duplicate triggers recovery of the matching pending messages only. |
| Missing required handler or destination | Strict startup or deployment fails visibly. A RabbitMQ return leaves durable work pending. Optional behaviours remain compatible. |
| Handler commits and settlement fails | Exactly one failed settlement observation appears. The handler result remains distinguishable and protected redelivery skips committed effects. |
| Consumer is cancelled while the connection stays open | The snapshot leaves active, one replacement receives a probe, and stopping produces no further subscription attempts. |

## Verification

Use xUnit theories, AutoFixture, Given/When/Then/And BDDfy fixtures and Shouldly with exact exception types. Unit tests use doubles and require no credentials. Run from the repository root after restore.

```sh
dotnet build src/Route66.slnx --configuration Release
dotnet test src/Route66.slnx --configuration Release --filter "Category!=Integration"
dotnet format src/Route66.slnx --verify-no-changes --no-restore
python -B .github/scripts/release.py check
python -B -m unittest discover -s .github/scripts -p "test_*.py"
python -B .github/scripts/smoke_packages.py
```

Mark external tests with `[Trait("Category", "Integration")]`. Run the [integration workflow](../.github/workflows/integration-tests.yml) against disposable brokers and stores, including SQL Server and an enabled Service Bus namespace. Exercise a real broker cancellation, channel loss, missing binding, filter mismatch and lock loss. Inspect Release TRX results and verify every enabled suite ran. Report skipped infrastructure explicitly. Confirm minimal, provider-only and combined consumers through the architecture and smoke checks.

## Verification record

The table records the original Phase 1 run against `main` at `7fb1275`. The [Phase 2 verification record](production-readiness-02-reliable-publishing.md#local-verification-record) covers the combined first-release schema. [Precise temporal keys](../src/Late4dTrain.Route66.Sagas/README.md#choosing-a-key-format) and [exact SQL Server identity](../src/Late4dTrain.Route66.Sagas.SqlServer/README.md#exact-keys) are defaults. [Required handlers](../README.md#require-an-event-handler-on-a-broker-receiver) and [mandatory event routes](../src/Late4dTrain.Route66.RabbitMq/README.md#requiring-a-route) remain opt-in.

| Check | Observed result on 17 December 2026 |
| --- | --- |
| Release build and component tests | Zero warnings and errors. All 951 non-integration cases passed. Formatting verification reported zero changes. |
| Packages and build tooling | 39 Python tests passed. Verified 25 packages, 17 component versions and 15 public consumers. All 25 NuGet packages declared MIT and contained the full [licence text](../LICENSE). |
| Full Release run | 1,217 passed, including the component tests, with zero skips and zero failures. All 38 required integration checks passed across seven TRX files. Used RabbitMQ 4.4, SQL Server 2022, PostgreSQL 17 with default pooling, a MongoDB 7 replica set, Azurite and the local Service Bus simulator. |
| Receiver recovery and settlement | On RabbitMQ, both queue recreation and closing the receiving connection produced one replacement consumer that processed a probe. The Service Bus simulator passed all four namespace scenarios including lock expiry, filtering and both session-based queries. Component tests verified failed settlement, cancellation, duplicate suppression and late callbacks. |
| Broker destinations | Verified mandatory publishing, an alternate exchange and replay after a returned publish. The [deployment verifier](../build/broker-routes.md) detected an absent binding and accepted both bindings after provisioning, using real management responses collected over HTTPS inside Docker. The host did not trust the temporary broker certificate. The Python HTTPS client and Azure Resource Manager responses were tested with doubles. |
| Saga identities | The original run verified distinct SQL Server keys and indexed lookups. The [current SQL identity tests](../src/Late4dTrain.Route66.Sagas.Tests/SqlServerSagaIdentityTests.cs) cover repeat setup, unsafe index settings and recovery of a pending terminal send after restart. |

**Deployment checks.** Run the integration workflow against the intended Azure services and check the actual deployment manifest with read-only management access. The local simulators do not establish cloud behaviour. Check PostgreSQL key comparison and the documented name and key limits before receiving traffic.

**PostgreSQL follow-up.** Earlier relational outbox runs intermittently lost a pooled connection during initialisation on Windows. The same failure reproduced on an unmodified export of `main` at `7fb1275`. Subsequent full runs passed with default pooling. No production pooling settings changed.

## Rollout, rollback and open risks

Provision the initial saga schema and validate key comparisons. Start one replica, check ownership and pending counts, then scale out using the same source and key conventions. Deploy telemetry before enabling strict mode per endpoint.

Revert route settings independently. Preserve committed workflow state and pending sends when stopping a deployment. Keep the same key convention throughout a workflow’s lifetime and verify receiver recovery backoff in staging.
